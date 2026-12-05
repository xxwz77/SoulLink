using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using SoulLink.Services;

namespace SoulLink.RdpRemoteMask;

internal sealed class MaskWindow : Form
{
    private const int Topmost = 0x8, Transparent = 0x20, ToolWindow = 0x80, Layered = 0x00080000, NoActivate = 0x08000000;
    private const uint Foreground = 3, DesktopSwitch = 0x20, SkipOwnProcess = 0x2;
    private const uint NoSize = 0x1, NoMove = 0x2, NoZOrder = 0x4, NoActivatePosition = 0x10;
    private const uint ShowWindow = 0x40, HideWindow = 0x80, DesktopReadObjects = 0x0001;
    private const int DisplayChange = 0x7E, HitTest = 0x84, MouseActivate = 0x21, HitTransparent = -1, DoNotActivate = 3;
    private static readonly nint TopmostWindow = new(-1);
    private static readonly Color MaskBackground = Color.FromArgb(30, 40, 55);
    private static readonly Color MarkerHighlight = Color.FromArgb(88, 98, 113);
    private static readonly Color TitleColor = Color.FromArgb(235, 240, 247);
    private static readonly Color HintColor = Color.FromArgb(176, 189, 207);
    private const string FontFamily = "Microsoft YaHei UI";
    private const string Hint = "自动模式下，点击 SoulLink 画面可恢复";

    internal readonly record struct Display(Rectangle Bounds, int ScalePercent);
    internal readonly record struct Marker(int X, int Y, byte Nonce);

    private readonly Func<Display[]?> _getDisplays;
    private readonly WinEvent _events;
    private readonly nint _foregroundHook;
    private readonly nint _desktopHook;
    private readonly byte _nonce = (byte)RandomNumberGenerator.GetInt32(256);
    private Rectangle? _bounds;
    private Marker? _marker;
    private Display[] _displays = [];
    private long _lease;
    private bool _painted;
    private bool _displayed;
    private bool _frontendOnly;
    internal bool Ready { get; }

    internal MaskWindow() : this(GetInputDesktopDisplays) { }

    internal MaskWindow(Func<Display[]?> getDisplays)
    {
        _getDisplays = getDisplays;
        ShowInTaskbar = false;
        TopMost = true;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = MaskBackground;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        _ = Handle;

        _events = OnWindowEvent;
        _foregroundHook = SetWinEventHook(Foreground, Foreground, 0, _events, 0, 0, SkipOwnProcess);
        _desktopHook = SetWinEventHook(DesktopSwitch, DesktopSwitch, 0, _events, 0, 0, SkipOwnProcess);
        Ready = _foregroundHook != 0 && _desktopHook != 0 && SetLayeredWindowAttributes(Handle, 0, 255, 2);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Topmost | Transparent | ToolWindow | Layered | NoActivate;
            return parameters;
        }
    }

    internal Marker? Renew(long expiresAt, bool frontendOnly = false)
    {
        if (_frontendOnly != frontendOnly) _painted = false;
        _frontendOnly = frontendOnly;
        _lease = expiresAt;
        RefreshMask();
        return _displayed && _bounds is { } virtualScreen && _marker is { } marker
            ? marker with { X = marker.X - virtualScreen.X, Y = marker.Y - virtualScreen.Y }
            : null;
    }

    internal bool Stop()
    {
        _lease = 0;
        Withdraw();
        return !IsHandleCreated || !IsWindowVisible(Handle) && DwmFlush() >= 0;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_bounds is not { } bounds || Environment.TickCount64 >= _lease) return;

        e.Graphics.Clear(MaskBackground);
        foreach (var display in _displays)
        {
            var area = display.Bounds;
            area.Offset(-bounds.X, -bounds.Y);
            DrawNotice(e.Graphics, area, display.ScalePercent, _frontendOnly ? "前端渲染已暂停" : "RDP 已暂停");
        }
        if (_marker is { } marker) DrawMarker(e.Graphics, marker.X - bounds.X, marker.Y - bounds.Y);
        _painted = true;
    }

    private void DrawMarker(Graphics graphics, int x, int y)
    {
        const int cellSize = 8;
        using var dark = new SolidBrush(MaskBackground);
        using var light = new SolidBrush(MarkerHighlight);
        for (int cell = 0; cell < 10; cell++)
        {
            bool highlighted = cell == 1 || (cell >= 2 && (_nonce & (1 << (cell - 2))) != 0);
            graphics.FillRectangle(highlighted ? light : dark, x + cell * cellSize, y, cellSize, cellSize);
        }
    }

    private static void DrawNotice(Graphics graphics, Rectangle area, int scalePercent, string caption)
    {
        float scale = Math.Min(scalePercent / 100f, Math.Max(0.5f, (area.Width - 24) / 380f));
        using var titleFont = new Font(FontFamily, 32 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var hintFont = new Font(FontFamily, 18 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        int titleHeight = (int)Math.Ceiling(44 * scale);
        int gap = (int)Math.Ceiling(8 * scale);
        int hintHeight = (int)Math.Ceiling(28 * scale);
        int y = area.Top + (area.Height - titleHeight - gap - hintHeight) / 2;
        var title = new Rectangle(area.Left, y, area.Width, titleHeight);
        var hint = new Rectangle(area.Left, title.Bottom + gap, area.Width, hintHeight);
        const TextFormatFlags alignment = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis
            | TextFormatFlags.PreserveGraphicsClipping;
        TextRenderer.DrawText(graphics, caption, titleFont, title, TitleColor, alignment);
        TextRenderer.DrawText(graphics, Hint, hintFont, hint, HintColor, alignment);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == MouseActivate || message.Msg == HitTest)
        {
            message.Result = message.Msg == MouseActivate ? DoNotActivate : HitTransparent;
            return;
        }
        base.WndProc(ref message);
        if (message.Msg == DisplayChange) RefreshMask();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Stop();
            if (_foregroundHook != 0) _ = UnhookWinEvent(_foregroundHook);
            if (_desktopHook != 0) _ = UnhookWinEvent(_desktopHook);
        }
        base.Dispose(disposing);
    }

    private void OnWindowEvent(nint hook, uint kind, nint hwnd, int objectId, int childId, uint thread, uint time)
        => RefreshMask();

    private void RefreshMask()
    {
        if (!Ready || Environment.TickCount64 >= _lease || _getDisplays() is not { Length: > 0 } displays)
        {
            Withdraw();
            return;
        }

        Rectangle bounds = displays[0].Bounds;
        Rectangle markerDisplay = bounds;
        for (int i = 1; i < displays.Length; i++)
        {
            var display = displays[i].Bounds;
            bounds = Rectangle.Union(bounds, display);
            if (display.Top < markerDisplay.Top || display.Top == markerDisplay.Top && display.Left < markerDisplay.Left)
                markerDisplay = display;
        }

        bool needsSize = _bounds != bounds || !IsWindowVisible(Handle);
        bool needsPaint = needsSize || !_painted || !_displays.AsSpan().SequenceEqual(displays);
        _bounds = bounds;
        _displays = displays;
        _marker = new(markerDisplay.Left + 6, markerDisplay.Top + 6, _nonce);
        uint flags = NoActivatePosition | ShowWindow | (needsSize ? 0 : NoMove | NoSize);
        if (!SetWindowPos(Handle, TopmostWindow, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags))
        {
            Withdraw();
            return;
        }

        if (needsPaint)
        {
            _painted = false;
            Invalidate();
            Update();
            if (DwmFlush() < 0)
            {
                Withdraw();
                return;
            }
        }

        if (!_painted || !IsWindowVisible(Handle) || (GetWindowLongW(Handle, -20) & Topmost) == 0 || !GetWindowRect(Handle, out var actual) ||
            Rectangle.FromLTRB(actual.Left, actual.Top, actual.Right, actual.Bottom) != bounds ||
            Environment.TickCount64 >= _lease)
        {
            Withdraw();
            return;
        }
        if (!_displayed)
            ApplicationLog.Write("remote-mask", "远端桌面遮罩已绘制");
        _displayed = true;
    }

    private void Withdraw()
    {
        if (IsHandleCreated && IsWindowVisible(Handle))
            _ = SetWindowPos(Handle, 0, 0, 0, 0, 0, NoActivatePosition | HideWindow | NoMove | NoSize | NoZOrder);
        _bounds = null;
        _marker = null;
        _displays = [];
        _painted = false;
        if (_displayed)
            ApplicationLog.Write("remote-mask", "遮罩已隐藏");
        _displayed = false;
    }

    private static Display[]? GetInputDesktopDisplays()
    {
        if (!IsInputDesktop()) return null;
        var screens = Screen.AllScreens;
        var displays = new Display[screens.Length];
        for (int i = 0; i < screens.Length; i++)
        {
            var bounds = screens[i].Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;
            var rectangle = new Rect { Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom };
            nint monitor = MonitorFromRect(ref rectangle, 0);
            int scale = monitor != 0 && GetScaleFactorForMonitor(monitor, out int percent) == 0 && percent > 0
                ? percent : 100;
            displays[i] = new(bounds, scale);
        }
        return displays;
    }

    private static bool IsInputDesktop()
    {
        nint input = OpenInputDesktop(0, false, DesktopReadObjects);
        if (input == 0) return false;
        try
        {
            var inputName = new StringBuilder(64);
            var threadName = new StringBuilder(64);
            return GetUserObjectInformationW(input, 2, inputName, 128, out _) &&
                GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), 2, threadName, 128, out _) &&
                string.Equals(inputName.ToString(), "Default", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(inputName.ToString(), threadName.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally { _ = CloseDesktop(input); }
    }

    private delegate void WinEvent(nint hook, uint kind, nint hwnd, int objectId, int childId, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref Rect bounds, uint flags);
    [DllImport("shcore.dll")] private static extern int GetScaleFactorForMonitor(nint monitor, out int percent);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);

    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module,
        WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hwnd, out Rect bounds);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder value, uint length, out uint needed);
}
