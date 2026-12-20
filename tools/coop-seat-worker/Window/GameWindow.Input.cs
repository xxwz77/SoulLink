using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow : IGameWindow
{
    internal bool NeedsStatue { get; set; }
    internal bool RevivedNearby { get; set; }
    internal Action<string>? ReportScreen { get; set; }
    internal Func<GameScreen, OpenCvSharp.Mat, string>? Consult { get; set; }
    public async Task ReturnMainAsync(CancellationToken ct, TimeSpan? limit = null)
    {
        using var screens = new GameScreens();
        await screens.WaitForWorldAsync(this, ReportScreen, Consult, ct, limit).ConfigureAwait(false);
    }


    private const uint KeyUpFlag = 0x0002;
    private const uint UnicodeFlag = 0x0004;
    private const uint ScanCodeFlag = 0x0008;
    private readonly Dictionary<ushort, Input> _pressedKeys = new();
    private readonly HashSet<uint> _pressedButtons = new();

    public void KeyDown(string key)
    {
        var code = VirtualKey(key);
        lock (_inputGate)
        {
            RequireForeground();
            if (_pressedKeys.ContainsKey(code)) return;
            uint mapped = MapVirtualKeyW(code, 4);
            if (mapped == 0) throw new InvalidOperationException($"无法映射按键 {key}。");
            uint flags = ScanCodeFlag | ((mapped >> 8) == 0xE0 ? 1u : 0u);
            var input = Key((ushort)(mapped & 0xff), flags);
            SendRequired(input);
            input.Data.Keyboard.Flags |= KeyUpFlag;
            _pressedKeys.Add(code, input);
            RequireForeground();
        }
    }

    public void KeyUp(string key)
    {
        var code = VirtualKey(key);
        lock (_inputGate)
        {
            if (!_pressedKeys.TryGetValue(code, out var release)) return;
            SendRequired(release);
            _pressedKeys.Remove(code);
        }
    }

    public void Press(string key)
    {
        lock (_inputGate)
        {
            RequireForeground();
            if (_pressedKeys.ContainsKey(VirtualKey(key))) return;
            KeyDown(key);
            try { _ct.WaitHandle.WaitOne(32); }
            finally { KeyUp(key); }
            RequireForeground();
        }
    }

    public void Move(int dx, int dy)
    {
        lock (_inputGate)
        {
            RequireForeground();
            SendRequired(Mouse(0x0001, dx, dy)); // MOUSEEVENTF_MOVE, as in BGI relative motion
            RequireForeground();
        }
    }

    public void MoveTo(int x, int y) => PositionMouse(x, y, false);
    public void MoveDragTo(int x, int y) => PositionMouse(x, y, true);

    internal static int AbsoluteCoordinate(int pixel, int origin, int extent)
    {
        long offset = (long)pixel - origin;
        if (offset < 0 || offset >= extent || extent > 65536)
            throw new NavigationFailure("拖动位置超出当前会话显示范围");
        return (int)((offset * 65536 + 32768) / extent);
    }

    private void PositionMouse(int x, int y, bool dragRetry)
    {
        lock (_inputGate)
        {
            RequireForeground();
            using var dpi = new DpiScope();
            var point = ToScreen(x, y);
            RequirePointInBoundWindow(point);
            if (dragRetry)
            {
                // Pixel centers on the virtual desktop, including negative monitor origins.
                int ax = AbsoluteCoordinate(point.X, GetSystemMetrics(76), GetSystemMetrics(78));
                int ay = AbsoluteCoordinate(point.Y, GetSystemMetrics(77), GetSystemMetrics(79));
                const uint moveAbsoluteVirtual = 0x0001 | 0x8000 | 0x4000;
                SendRequired(Mouse(moveAbsoluteVirtual, ax, ay));
                if (!GetCursorPos(out var actual) || Math.Abs(actual.X - point.X) > 1 || Math.Abs(actual.Y - point.Y) > 1)
                    throw new NavigationFailure("重拖时鼠标未到达指定位置");
            }
            else if (!SetCursorPos(point.X, point.Y)) ThrowInputError();
            RequireForeground();
        }
    }

    public void Click(int x, int y)
    {
        lock (_inputGate)
        {
            MoveTo(x, y);
            MouseDownAt(x, y);
            try { _ct.WaitHandle.WaitOne(36); }
            finally { MouseUp("left"); }
            RequireForeground();
        }
    }

    internal void MouseDownAt(int x, int y)
    {
        lock (_inputGate)
        {
            using var dpi = new DpiScope();
            var target = ToScreen(x, y);
            if (!GetCursorPos(out var point) || point.X != target.X || point.Y != target.Y)
                throw new NavigationFailure("点击前鼠标位置发生变化");
            RequirePointInBoundWindow(point);
            MouseDown("left");
        }
    }

    public void MouseDown(string button)
    {
        var (down, up) = Button(button);
        lock (_inputGate)
        {
            RequireForeground();
            if (_pressedButtons.Contains(up)) return;
            using var dpi = new DpiScope();
            if (!GetCursorPos(out var point)) ThrowInputError();
            RequirePointInBoundWindow(point);
            RequireForeground();
            SendRequired(Mouse(down));
            _pressedButtons.Add(up);
            RequireForeground();
        }
    }

    public void MouseUp(string button)
    {
        var (_, up) = Button(button);
        lock (_inputGate)
        {
            if (!_pressedButtons.Contains(up)) return;
            SendRequired(Mouse(up));
            _pressedButtons.Remove(up);
        }
    }

    public void Wheel(int delta) => SendWheel(delta, null);

    internal void WheelAt(int x, int y, int delta) => SendWheel(delta, (x, y));

    private void SendWheel(int delta, (int X, int Y)? expected)
    {
        lock (_inputGate)
        {
            RequireForeground();
            using var dpi = new DpiScope();
            if (!GetCursorPos(out var point)) ThrowInputError();
            if (expected is { } at)
            {
                var target = ToScreen(at.X, at.Y);
                if (point.X != target.X || point.Y != target.Y)
                    throw new NavigationFailure("缩放前鼠标位置发生变化");
            }
            RequirePointInBoundWindow(point);
            RequireForeground();
            SendRequired(Mouse(0x0800, value: unchecked((uint)delta)));
            RequireForeground();
        }
    }

    public void InputText(string value)
    {
        lock (_inputGate)
        {
            foreach (char character in value)
            {
                RequireForeground();
                if (char.IsAsciiDigit(character))
                {
                    Press(character.ToString());
                    continue;
                }
                Input[] chars = [Key(character, UnicodeFlag), Key(character, UnicodeFlag | KeyUpFlag)];
                uint sent = SendInput((uint)chars.Length, chars, Marshal.SizeOf<Input>());
                if (sent == chars.Length) continue;
                if (sent == 1) TrySend(chars[1]);
                ThrowInputError();
            }
            RequireForeground();
        }
    }

    public void ReleaseAll()
    {
        lock (_inputGate)
        {
            // Release only keys and buttons this instance successfully pressed, even after focus changes.
            foreach (var (code, release) in _pressedKeys.ToArray())
                if (TrySend(release)) _pressedKeys.Remove(code);
            foreach (var up in _pressedButtons.ToArray())
                if (TrySend(Mouse(up))) _pressedButtons.Remove(up);
        }
    }

    private NativePoint ToScreen(int x, int y)
    {
        if (x is < 0 or >= Width || y is < 0 or >= Height)
            throw new ArgumentOutOfRangeException(nameof(x), "坐标超出原神客户区。");
        var (client, origin) = ClientBounds();
        return new NativePoint { X = origin.X + x * client.Width / Width, Y = origin.Y + y * client.Height / Height };
    }

    private void RequirePointInBoundWindow(NativePoint point)
    {
        if (GetAncestor(WindowFromPoint(point), 2) != _window)
            throw new NavigationFailure("原神窗口的目标位置不可接收输入");
    }

    private static (uint Down, uint Up) Button(string button) => button.ToUpperInvariant() switch
    {
        "LEFT" or "LBUTTON" or "VK_LBUTTON" => (0x0002, 0x0004),
        "RIGHT" or "RBUTTON" or "VK_RBUTTON" => (0x0008, 0x0010),
        "MIDDLE" or "MBUTTON" or "VK_MBUTTON" => (0x0020, 0x0040),
        _ => throw new ArgumentException("未识别的鼠标按键。", nameof(button))
    };

    private static ushort VirtualKey(string value)
    {
        var key = value.Trim().ToUpperInvariant();
        if (key.StartsWith("VK_", StringComparison.Ordinal)) key = key[3..];
        if (key.Length == 1 && (char.IsAsciiLetterUpper(key[0]) || char.IsAsciiDigit(key[0]))) return key[0];
        if (key.Length is 2 or 3 && key[0] == 'F' && ushort.TryParse(key.AsSpan(1), out var number)
            && number is >= 1 and <= 12) return (ushort)(0x6F + number);
        return key switch
        {
            "ESC" or "ESCAPE" => 0x1B,
            "SPACE" or "SPACEBAR" => 0x20,
            "ENTER" or "RETURN" => 0x0D,
            "TAB" => 0x09,
            "BACK" or "BACKSPACE" => 0x08,
            "DELETE" or "DEL" => 0x2E,
            "SHIFT" or "LSHIFT" or "LEFTSHIFT" => 0xA0,
            "RSHIFT" or "RIGHTSHIFT" => 0xA1,
            "CTRL" or "CONTROL" or "LCTRL" or "LCONTROL" or "LEFTCTRL" => 0xA2,
            "RCTRL" or "RCONTROL" or "RIGHTCTRL" => 0xA3,
            "ALT" or "MENU" or "LALT" or "LMENU" or "LEFTALT" => 0xA4,
            "RALT" or "RMENU" or "RIGHTALT" => 0xA5,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            _ => throw new ArgumentException($"未识别的键盘按键 {value}。", nameof(value))
        };
    }

    private static Input Key(ushort scan, uint flags) => new()
    {
        Type = 1,
        Data = new InputUnion { Keyboard = new KeyInput { Scan = scan, Flags = flags } }
    };

    private static Input Mouse(uint flags, int dx = 0, int dy = 0, uint value = 0) => new()
    {
        Data = new InputUnion { Mouse = new MouseInput { X = dx, Y = dy, Flags = flags, Value = value } }
    };

    private static void SendRequired(Input input)
    {
        if (!TrySend(input)) ThrowInputError();
    }

    private static bool TrySend(Input input) => SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;
    private static void ThrowInputError() => throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows 拒绝录入原神窗口输入。");

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Value, Flags, Time; public nuint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort VirtualKey, Scan; public uint Flags, Time; public nuint ExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint key, uint mapType);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
}
