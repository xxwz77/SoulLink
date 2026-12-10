using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static SoulLink.SafeShell.NativeMethods;

namespace SoulLink.SafeShell;

/// <summary>
/// 按需创建的纯 Win32 GDI 黑底托盘弹窗：
/// - 平时不创建任何窗口或图形表面；
/// - 呼出时创建，失焦 / Esc / 点击后立即 DestroyWindow 释放全部资源。
/// </summary>
internal sealed class TrayPopupWindow : IDisposable
{
    private const string WindowClassName = "SoulLink.SafeShell.TrayPopup";
    private const int PopupWidth = 280;
    private const int HeaderHeight = 28;
    private const int RowHeight = 30;
    private const int PaddingY = 6;
    private const int EmptyHeight = 36;

    private readonly List<TrayIconEntry> _items = new();
    private readonly Action? _onClosed;
    private WndProcDelegate? _wndProcKeepAlive;
    private bool _classRegistered;
    private IntPtr _hwnd;
    private int _selectedIndex = -1;
    private bool _trackingMouseLeave;

    public bool IsOpen => _hwnd != IntPtr.Zero;

    public TrayPopupWindow(Action? onClosed = null)
    {
        _onClosed = onClosed;
    }

    public void Show(List<TrayIconEntry> items, POINT anchorPt)
    {
        if (_hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(_hwnd);
            return;
        }

        _items.Clear();
        _items.AddRange(items);
        _selectedIndex = _items.Count > 0 ? 0 : -1;

        EnsureClassRegistered();

        int maxVisibleRows = Math.Min(_items.Count, 14);
        int contentHeight = _items.Count == 0 ? EmptyHeight : maxVisibleRows * RowHeight;
        int totalHeight = HeaderHeight + PaddingY * 2 + contentHeight;

        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        IntPtr monitor = MonitorFromPoint(anchorPt, MONITOR_DEFAULTTOPRIMARY);
        RECT work = GetMonitorInfoW(monitor, ref mi)
            ? mi.rcWork
            : new RECT
            {
                Left = 0,
                Top = 0,
                Right = GetSystemMetrics(SM_CXSCREEN),
                Bottom = GetSystemMetrics(SM_CYSCREEN)
            };

        int x = anchorPt.X - PopupWidth / 2;
        int minX = work.Left + 8;
        int maxX = Math.Max(minX, work.Right - PopupWidth - 8);
        x = Math.Clamp(x, minX, maxX);

        int y = work.Bottom - totalHeight - 24;
        if (y < work.Top + 8)
        {
            y = work.Top + 8;
        }

        _hwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
            WindowClassName,
            "SoulLink SafeShell Tray",
            WS_POPUP,
            x, y, PopupWidth, totalHeight,
            IntPtr.Zero,
            IntPtr.Zero,
            GetModuleHandleW(null),
            IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
        {
            ShowWindow(_hwnd, SW_SHOW);
            SetForegroundWindow(_hwnd);
        }
    }

    public void Close()
    {
        if (_hwnd != IntPtr.Zero)
        {
            IntPtr h = _hwnd;
            _hwnd = IntPtr.Zero;
            DestroyWindow(h);
        }
    }

    private void EnsureClassRegistered()
    {
        if (_classRegistered)
        {
            return;
        }

        _wndProcKeepAlive = WndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
            hInstance = GetModuleHandleW(null),
            hCursor = LoadCursorW(IntPtr.Zero, IDC_ARROW),
            lpszClassName = WindowClassName,
        };
        RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return new IntPtr(1);
            case WM_PAINT:
                Paint(hWnd);
                return IntPtr.Zero;
            case WM_MOUSEMOVE:
                OnMouseMove(hWnd, GetY(lParam));
                return IntPtr.Zero;
            case WM_MOUSELEAVE:
                _trackingMouseLeave = false;
                if (_selectedIndex != -1)
                {
                    _selectedIndex = -1;
                    InvalidateRect(hWnd, IntPtr.Zero, false);
                }
                return IntPtr.Zero;
            case WM_LBUTTONUP:
                ActivateItemAt(hWnd, GetY(lParam), isRightClick: false);
                return IntPtr.Zero;
            case WM_RBUTTONUP:
                ActivateItemAt(hWnd, GetY(lParam), isRightClick: true);
                return IntPtr.Zero;
            case WM_KEYDOWN:
                OnKeyDown(hWnd, (int)wParam.ToInt64());
                return IntPtr.Zero;
            case WM_ACTIVATE:
                if (((int)wParam.ToInt64() & 0xFFFF) == WA_INACTIVE)
                {
                    Close();
                }
                return IntPtr.Zero;
            case WM_DESTROY:
                _hwnd = IntPtr.Zero;
                _trackingMouseLeave = false;
                _items.Clear();
                _onClosed?.Invoke();
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private void OnMouseMove(IntPtr hWnd, int y)
    {
        if (!_trackingMouseLeave)
        {
            var tme = new TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                dwFlags = TME_LEAVE,
                hwndTrack = hWnd
            };
            _trackingMouseLeave = TrackMouseEvent(ref tme);
        }

        int hit = HitTestRow(y);
        if (hit != _selectedIndex)
        {
            _selectedIndex = hit;
            InvalidateRect(hWnd, IntPtr.Zero, false);
        }
    }

    private void OnKeyDown(IntPtr hWnd, int vk)
    {
        switch (vk)
        {
            case VK_ESCAPE:
                Close();
                break;
            case VK_UP:
                if (_items.Count > 0)
                {
                    _selectedIndex = _selectedIndex <= 0 ? _items.Count - 1 : _selectedIndex - 1;
                    InvalidateRect(hWnd, IntPtr.Zero, false);
                }
                break;
            case VK_DOWN:
                if (_items.Count > 0)
                {
                    _selectedIndex = (_selectedIndex + 1) % _items.Count;
                    InvalidateRect(hWnd, IntPtr.Zero, false);
                }
                break;
            case VK_RETURN:
                if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
                {
                    var item = _items[_selectedIndex];
                    GetCursorPos(out POINT screenPt);
                    Close();
                    TrayHostWindow.SendIconCallback(item, isRightClick: false, screenPt.X, screenPt.Y);
                }
                break;
        }
    }

    private void ActivateItemAt(IntPtr hWnd, int y, bool isRightClick)
    {
        int idx = HitTestRow(y);
        if (idx < 0 || idx >= _items.Count)
        {
            return;
        }

        var item = _items[idx];
        var pt = new POINT { X = 16, Y = y };
        ClientToScreen(hWnd, ref pt);

        Close();
        TrayHostWindow.SendIconCallback(item, isRightClick, pt.X, pt.Y);
    }

    private int HitTestRow(int y)
    {
        int startY = HeaderHeight + PaddingY;
        if (y < startY || _items.Count == 0)
        {
            return -1;
        }
        int idx = (y - startY) / RowHeight;
        return idx >= 0 && idx < _items.Count ? idx : -1;
    }

    private void Paint(IntPtr hWnd)
    {
        IntPtr hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
        if (hdc == IntPtr.Zero)
        {
            return;
        }

        IntPtr bgBrush = CreateSolidBrush(Rgb(20, 20, 20));
        IntPtr borderBrush = CreateSolidBrush(Rgb(56, 56, 56));
        IntPtr hoverBrush = CreateSolidBrush(Rgb(44, 44, 44));
        IntPtr dividerBrush = CreateSolidBrush(Rgb(38, 38, 38));
        IntPtr font = GetStockObject(DEFAULT_GUI_FONT);
        IntPtr oldFont = SelectObject(hdc, font);

        try
        {
            int contentHeight = _items.Count == 0 ? EmptyHeight : Math.Min(_items.Count, 14) * RowHeight;
            int totalHeight = HeaderHeight + PaddingY * 2 + contentHeight;

            var fullRect = new RECT { Left = 0, Top = 0, Right = PopupWidth, Bottom = totalHeight };
            FillRect(hdc, ref fullRect, bgBrush);

            SetBkMode(hdc, TRANSPARENT);

            // 标题栏
            SetTextColor(hdc, Rgb(170, 170, 170));
            var headerRect = new RECT { Left = 12, Top = 0, Right = PopupWidth - 12, Bottom = HeaderHeight };
            DrawTextW(hdc, $"安全桌面托盘 ({_items.Count})", -1, ref headerRect, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);

            var divRect = new RECT { Left = 1, Top = HeaderHeight, Right = PopupWidth - 1, Bottom = HeaderHeight + 1 };
            FillRect(hdc, ref divRect, dividerBrush);

            if (_items.Count == 0)
            {
                SetTextColor(hdc, Rgb(130, 130, 130));
                var emptyRect = new RECT
                {
                    Left = 12,
                    Top = HeaderHeight + PaddingY,
                    Right = PopupWidth - 12,
                    Bottom = HeaderHeight + PaddingY + EmptyHeight
                };
                DrawTextW(hdc, "暂无已注册的托盘图标", -1, ref emptyRect, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
            }
            else
            {
                int maxRows = Math.Min(_items.Count, 14);
                for (int i = 0; i < maxRows; i++)
                {
                    int rowTop = HeaderHeight + PaddingY + i * RowHeight;
                    var rowRect = new RECT
                    {
                        Left = 4,
                        Top = rowTop,
                        Right = PopupWidth - 4,
                        Bottom = rowTop + RowHeight
                    };

                    if (i == _selectedIndex)
                    {
                        FillRect(hdc, ref rowRect, hoverBrush);
                    }

                    var item = _items[i];
                    if (item.HIcon != IntPtr.Zero)
                    {
                        DrawIconEx(hdc, 12, rowTop + (RowHeight - 16) / 2, item.HIcon, 16, 16, 0, IntPtr.Zero, DI_NORMAL);
                    }

                    SetTextColor(hdc, Rgb(238, 238, 238));
                    var textRect = new RECT
                    {
                        Left = 36,
                        Top = rowTop,
                        Right = PopupWidth - 12,
                        Bottom = rowTop + RowHeight
                    };
                    DrawTextW(hdc, item.GetDisplayText(), -1, ref textRect, DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
                }
            }

            FrameRect(hdc, ref fullRect, borderBrush);
        }
        finally
        {
            SelectObject(hdc, oldFont);
            DeleteObject(bgBrush);
            DeleteObject(borderBrush);
            DeleteObject(hoverBrush);
            DeleteObject(dividerBrush);
            EndPaint(hWnd, ref ps);
        }
    }

    public void Dispose()
    {
        Close();
    }
}
