using System;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2 || !Guid.TryParseExact(args[0], "N", out var id)
            || !uint.TryParse(args[1], out uint parentPid) || parentPid == 0) return 1;
        try
        {
            using var pipe = new NamedPipeClientStream(".", RdpFileDropPortalWire.PipePrefix + id.ToString("N"),
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification, HandleInheritability.None);
            pipe.Connect(5000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint actualParent)
                || actualParent != parentPid) return RdpFileDropPortalWire.AccessDeniedExitCode;
            ApplicationConfiguration.Initialize();
            using var context = new ApplicationContext();
            ExplorerDropTarget target;
            try { target = new ExplorerDropTarget(context, pipe, parentPid); }
            catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
            {
                RdpFileDropPortalWire.WriteStartupAsync(pipe, RdpFileDropPortalStatus.DropTargetUnavailable)
                    .GetAwaiter().GetResult();
                return 1;
            }
            using (target)
            {
                RdpFileDropPortalWire.WriteStartupAsync(pipe, target.Status).GetAwaiter().GetResult();
                if (target.Status != RdpFileDropPortalStatus.Ready) return 1;
                Application.Run(context);
                return 0;
            }
        }
        catch (UnauthorizedAccessException) { return RdpFileDropPortalWire.AccessDeniedExitCode; }
        catch (IOException) { return 1; }
        catch (TimeoutException) { return 1; }
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,
        out uint pid);
}

internal sealed class ExplorerDropTarget : Form
{
    private const uint CaptureStart = 8, CaptureEnd = 9, DragDropStart = 14, DragDropEnd = 15;
    private const int MouseMoveMessage = 0x0200, LowLevelMouseHook = 14;
    private const int TargetSize = 30;
    private static readonly IntPtr Topmost = new(-1);

    private readonly ApplicationContext _context;
    private readonly NamedPipeClientStream _pipe;
    private readonly uint _parentPid;
    private readonly WinEvent _captureChanged;
    private readonly MouseEvent _mouseMoved;
    private readonly IntPtr _captureHook;
    private IntPtr _mouseHook;
    private IntPtr _capturedWindow;
    private IntPtr _rdpWindow;
    private Rectangle _targetBounds;
    private bool _moveQueued;
    private bool _sending;
    internal RdpFileDropPortalStatus Status => _captureHook != IntPtr.Zero
        ? RdpFileDropPortalStatus.Ready : RdpFileDropPortalStatus.ExplorerTrackingUnavailable;

    internal ExplorerDropTarget(ApplicationContext context, NamedPipeClientStream pipe, uint parentPid)
    {
        _context = context;
        _pipe = pipe;
        _parentPid = parentPid;
        AllowDrop = true;
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(24, 84, 136);
        _ = Handle;

        _captureChanged = CaptureChanged;
        _mouseMoved = MouseMoved;
        _captureHook = SetWinEventHook(CaptureStart, DragDropEnd, IntPtr.Zero, _captureChanged, 0, 0, 2);
        if (_captureHook != IntPtr.Zero) _ = WatchOwnerAsync();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return parameters;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var pen = new Pen(Color.White, 1.5f);
        int centerX = ClientSize.Width / 2, centerY = ClientSize.Height / 2;
        e.Graphics.DrawRectangle(pen, centerX - 7, centerY - 2, 14, 8);
        e.Graphics.DrawLine(pen, centerX, centerY - 8, centerX, centerY + 2);
        e.Graphics.DrawLines(pen, new Point[] { new(centerX - 3, centerY - 1), new(centerX, centerY + 2),
            new(centerX + 3, centerY - 1) });
    }

    protected override void OnDragEnter(DragEventArgs e) => OnDragOver(e);

    protected override void OnDragOver(DragEventArgs e)
    {
        e.Effect = !_sending && _rdpWindow != IntPtr.Zero
            && (e.AllowedEffect & DragDropEffects.Copy) != 0
            && e.Data?.GetDataPresent(DataFormats.FileDrop, autoConvert: false) == true
            ? DragDropEffects.Copy : DragDropEffects.None;
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        IntPtr window = _rdpWindow;
        HideTarget();
        if (_sending || window == IntPtr.Zero || (e.AllowedEffect & DragDropEffects.Copy) == 0
            || e.Data?.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] paths
            || paths.Length is 0 or > RdpFileDropPortalWire.MaxPaths) return;
        e.Effect = DragDropEffects.Copy;
        _ = SendAsync(new RdpFileDropPortalRequest(window.ToInt64(), e.X, e.Y, paths));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopTracking();
            if (_captureHook != IntPtr.Zero) UnhookWinEvent(_captureHook);
        }
        base.Dispose(disposing);
    }

    private async Task WatchOwnerAsync()
    {
        try { await _pipe.ReadAsync(new byte[1]).ConfigureAwait(false); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        if (IsHandleCreated && !IsDisposed)
        {
            try { BeginInvoke(_context.ExitThread); }
            catch (InvalidOperationException) { }
        }
    }

    private async Task SendAsync(RdpFileDropPortalRequest request)
    {
        _sending = true;
        try { await RdpFileDropPortalWire.WriteAsync(_pipe, request); }
        catch (IOException) { _context.ExitThread(); }
        finally { _sending = false; }
    }

    private void CaptureChanged(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (type == CaptureEnd || type == DragDropEnd)
        {
            if (_capturedWindow == IntPtr.Zero || (window != _capturedWindow
                && (type != DragDropEnd || GetWindowThreadProcessId(_capturedWindow, out _) != thread))) return;
            StopTracking();
            _ = HideAfterDropAsync();
            return;
        }
        if ((type != CaptureStart && type != DragDropStart)
            || window == IntPtr.Zero || objectId != 0 || childId != 0
            || (type == CaptureStart && !ClassName(window, "CLIPBRDWNDCLASS"))
            || !IsExplorerWindow(window)) return;

        var info = new ThreadInfo { Size = Marshal.SizeOf<ThreadInfo>() };
        if (!GetGUIThreadInfo(thread, ref info) || info.Capture == IntPtr.Zero) return;
        if (type == CaptureStart && info.Capture != window) return;
        if (type == DragDropStart && GetWindowThreadProcessId(info.Capture, out _) != thread) return;
        _capturedWindow = info.Capture;
        if (_mouseHook == IntPtr.Zero)
            _mouseHook = SetWindowsHookEx(LowLevelMouseHook, _mouseMoved, GetModuleHandle(null), 0);
        UpdateTarget();
    }

    private async Task HideAfterDropAsync()
    {
        // Capture can end before OLE finishes delivering the final Drop callback.
        await Task.Delay(180);
        if (_capturedWindow == IntPtr.Zero && !IsDisposed) HideTarget();
    }

    private IntPtr MouseMoved(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && message == MouseMoveMessage && !_moveQueued)
        {
            _moveQueued = true;
            BeginInvoke((Action)(() =>
            {
                _moveQueued = false;
                UpdateTarget();
            }));
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private void UpdateTarget()
    {
        if (_sending || _capturedWindow == IntPtr.Zero || !GetCursorPos(out Point point))
        {
            HideTarget();
            return;
        }

        IntPtr hit = WindowFromPoint(point);
        IntPtr rdpWindow = hit == Handle && _targetBounds.Contains(point) ? _rdpWindow : FindRdpWindow(hit);
        if (rdpWindow == IntPtr.Zero || !GetWindowRect(rdpWindow, out var rect))
        {
            HideTarget();
            return;
        }
        var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        if (bounds.Width < TargetSize || bounds.Height < TargetSize || !bounds.Contains(point))
        {
            HideTarget();
            return;
        }

        if (rdpWindow == _rdpWindow && _targetBounds.Contains(point)) return;
        int x = Math.Clamp(point.X - TargetSize / 2, bounds.Left, bounds.Right - TargetSize);
        int y = Math.Clamp(point.Y - TargetSize / 2, bounds.Top, bounds.Bottom - TargetSize);
        if (!SetWindowPos(Handle, Topmost, x, y, TargetSize, TargetSize, 0x0050)) return;
        _targetBounds = new Rectangle(x, y, TargetSize, TargetSize);
        _rdpWindow = rdpWindow;
    }

    private IntPtr FindRdpWindow(IntPtr hit)
    {
        if (hit == IntPtr.Zero || GetWindowThreadProcessId(hit, out uint pid) == 0 || pid != _parentPid)
            return IntPtr.Zero;
        return RdpFileDropViewport.FindMainWindow(hit);
    }

    private void HideTarget()
    {
        if (_rdpWindow == IntPtr.Zero) return;
        _rdpWindow = IntPtr.Zero;
        _targetBounds = Rectangle.Empty;
        ShowWindow(Handle, 0);
    }

    private void StopTracking()
    {
        _capturedWindow = IntPtr.Zero;
        if (_mouseHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
    }

    private static bool IsExplorerWindow(IntPtr window)
    {
        if (GetWindowThreadProcessId(window, out uint pid) == 0 || pid == 0) return false;
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid) return false;
        var executable = new StringBuilder(1024);
        int length = executable.Capacity;
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        return QueryFullProcessImageName(process, 0, executable, ref length)
            && string.Equals(executable.ToString(), shell, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ClassName(IntPtr window, string name)
    {
        var text = new StringBuilder(64);
        return GetClassName(window, text, text.Capacity) == name.Length
            && string.Equals(text.ToString(), name, StringComparison.Ordinal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, Menu, MoveSize, Caret;
        public WindowRect CaretRect;
    }

    private delegate void WinEvent(IntPtr hook, uint type, IntPtr window, int objectId, int childId,
        uint thread, uint time);
    private delegate IntPtr MouseEvent(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEvent callback,
        uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(int kind, MouseEvent hook, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder text, int maxLength);
    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo info);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? module);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        StringBuilder image, ref int length);
}
