using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private const int WmSizing = 0x0214;
    private const int WmExitSizeMove = 0x0232;
    private const uint KeepZOrderAndActivation = 0x0014;
    private Size _lastNormalWindowSize;
    private bool _windowSizeRestored;
    private Size _normalWindowMinimum;

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    private void RestoreWindowSize(ConfigStore.UiState state)
    {
        _normalWindowMinimum = new Size(MinWidth, MinHeight);
        _lastNormalWindowSize = new Size(IsWindowDimension(state.Width) ? state.Width : Width,
            IsWindowDimension(state.Height) ? state.Height : Height);
        DpiChanged += (_, _) =>
            Dispatcher.InvokeAsync(UpdateWindowResizeMinimum, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static bool IsWindowDimension(double value) => value is > 0 and <= 100_000;

    private bool TryGetWindowWorkArea(nint hwnd, out NativeRect work)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(hwnd, 2);
        if (monitor != 0 && GetMonitorInfo(monitor, ref info))
        {
            work = info.WorkArea;
            return true;
        }
        work = default;
        return false;
    }

    private void FitRestoredWindowToWorkArea()
    {
        if (_windowSizeRestored) return;
        _windowSizeRestored = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (WindowState != WindowState.Normal || !TryGetWindowWorkArea(hwnd, out var work) ||
            !GetWindowRect(hwnd, out var window)) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        int workWidth = work.Right - work.Left, workHeight = work.Bottom - work.Top;
        MinWidth = Math.Min(_normalWindowMinimum.Width, workWidth / dpi.DpiScaleX);
        MinHeight = Math.Min(_normalWindowMinimum.Height, workHeight / dpi.DpiScaleY);
        int width = WindowPixels(_lastNormalWindowSize.Width, MinWidth, MaxWidth, workWidth, dpi.DpiScaleX);
        int height = WindowPixels(_lastNormalWindowSize.Height, MinHeight, MaxHeight, workHeight, dpi.DpiScaleY);
        int left = Math.Clamp((window.Left + window.Right - width) / 2, work.Left, work.Right - width);
        int top = Math.Clamp((window.Top + window.Bottom - height) / 2, work.Top, work.Bottom - height);
        if (window.Left != left || window.Top != top || window.Right - window.Left != width ||
            window.Bottom - window.Top != height)
            SetWindowPos(hwnd, 0, left, top, width, height, KeepZOrderAndActivation);
    }

    private static int WindowPixels(double saved, double minimum, double maximum, int work, double scale)
    {
        double minimumPixels = Math.Min(work, Math.Ceiling(minimum * scale));
        double maximumPixels = Math.Max(minimumPixels, Math.Min(work, Math.Floor(maximum * scale)));
        return (int)Math.Clamp(Math.Round(saved * scale), minimumPixels, maximumPixels);
    }

    private void UpdateWindowResizeMinimum()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!_windowSizeRestored || _chromeFullscreen || !TryGetWindowWorkArea(hwnd, out var work)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        MinWidth = Math.Min(_normalWindowMinimum.Width, (work.Right - work.Left) / dpi.DpiScaleX);
        MinHeight = Math.Min(_normalWindowMinimum.Height, (work.Bottom - work.Top) / dpi.DpiScaleY);
    }

    private void RememberNormalWindowSize()
    {
        if (_chromeFullscreen) return;
        var size = WindowState == WindowState.Normal
            ? new Size(ActualWidth, ActualHeight)
            : RestoreBounds.Size;
        if (IsWindowDimension(size.Width) && IsWindowDimension(size.Height))
            _lastNormalWindowSize = size;
    }

    private void SaveWindowSize()
    {
        RememberNormalWindowSize();
        if (!IsWindowDimension(_lastNormalWindowSize.Width) || !IsWindowDimension(_lastNormalWindowSize.Height)) return;
        var state = ConfigStore.LoadState();
        bool maximized = !_chromeFullscreen && WindowState == WindowState.Maximized;
        if (Math.Abs(state.Width - _lastNormalWindowSize.Width) < 0.01 &&
            Math.Abs(state.Height - _lastNormalWindowSize.Height) < 0.01 && state.Maximized == maximized) return;
        state.Width = _lastNormalWindowSize.Width;
        state.Height = _lastNormalWindowSize.Height;
        state.Maximized = maximized;
        ConfigStore.SaveState(state);
    }

    private nint WindowSizingHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmExitSizeMove)
        {
            // The managed size has settled after Windows exits its native drag loop.
            Dispatcher.InvokeAsync(() =>
            {
                UpdateWindowResizeMinimum();
                SaveWindowSize();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }
        if (msg != WmSizing || lParam == 0 || WindowState != WindowState.Normal ||
            _chromeFullscreen || _activePage != "console" || ConsoleView.LockedViewportRatio <= 0 ||
            !GetWindowRect(hwnd, out var current) || !TryGetWindowWorkArea(hwnd, out var work))
            return 0;

        var dpi = VisualTreeHelper.GetDpi(this);
        int minWidth = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        int minHeight = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
        double maxWidth = Math.Max(minWidth, Math.Min(MaxWidth * dpi.DpiScaleX, work.Right - work.Left));
        double maxHeight = Math.Max(minHeight, Math.Min(MaxHeight * dpi.DpiScaleY, work.Bottom - work.Top));
        var proposed = Marshal.PtrToStructure<NativeRect>(lParam);
        if (proposed.Right <= proposed.Left || proposed.Bottom <= proposed.Top) return 0;
        var bounds = RdpAspectSizing.Resize((int)wParam,
            new Rect(proposed.Left, proposed.Top, proposed.Right - proposed.Left, proposed.Bottom - proposed.Top),
            new Size(current.Right - current.Left, current.Bottom - current.Top),
            new Size(minWidth, minHeight), new Size(maxWidth, maxHeight), ConsoleView.LockedViewportRatio,
            width => ConsoleView.GetViewportInsets(width, current.Right - current.Left,
                current.Bottom - current.Top, dpi));

        proposed.Left = (int)Math.Round(bounds.Left);
        proposed.Top = (int)Math.Round(bounds.Top);
        proposed.Right = proposed.Left + (int)bounds.Width;
        proposed.Bottom = proposed.Top + (int)bounds.Height;
        Marshal.StructureToPtr(proposed, lParam, false);
        handled = true;
        return 1;
    }
}
