using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private IDisposable? _viewportAspectTick;

    private bool ShowsRdpViewport => _initialized && !_isFullScreen && ViewPage.Visibility == Visibility.Visible;
    private bool AspectPageVisible => ShowsRdpViewport && IsVisible && !_pageHidden;
    private bool ViewportAspectRequested => App.Config.Settings.RdpLockSingleViewportAspect;
    private bool UseTiledAspect => AspectPageVisible && ViewportAspectRequested && !HasNativeTab(_viewing) &&
        CurrentLayoutMode != ConsoleLayoutMode.Single;

    internal double LockedViewportRatio
    {
        get
        {
            if(!AspectPageVisible || !ViewportAspectRequested)return 0;
            if(CurrentLayoutMode!=ConsoleLayoutMode.Single)return 0;
            if(HasNativeTab(_viewing))return 0;
            return CurrentLayoutMode==ConsoleLayoutMode.Single?_focusTile?.DesktopAspect??0:0;
        }
    }

    private void StartViewportAspectWatch()
    {
        _viewportAspectTick ??= TickHub.Register("Rdp.ViewportAspect", 1, () => RefreshViewportAspect(readSource: true));
        RefreshViewportAspect(readSource: true);
    }

    private void StopViewportAspectWatch()
    {
        _viewportAspectTick?.Dispose();
        _viewportAspectTick = null;
        ViewportAspect.SetAspect(0, default);
        foreach (var tile in _tiles) tile.AspectViewport.SetAspect(0, default);
    }

    private void RefreshViewportAspect(bool readSource = false)
    {
        bool active = AspectPageVisible;
        bool native = HasNativeTab(_viewing);
        bool gpuFitsSurface = false;
        if (native && _viewing is { } row && _nativeTabs.TryGetValue(row.Account.Id, out var tab) &&
            tab.Surface.Tag is NativeRdpViewportBinding binding &&
            tab.Live?.ApplyGpuViewportFit(binding.Preferences()) is { } gpuRaster)
        {
            tab.Raster = gpuRaster;
            gpuFitsSurface = true;
        }
        bool tiled = !native && CurrentLayoutMode != ConsoleLayoutMode.Single;
        bool tiledLock = UseTiledAspect;
        bool pixelsChanged = false;
        foreach (var tile in _tiles)
        {
            bool focused = ReferenceEquals(tile, _focusTile);
            if (active && (focused || tiled && (tiledLock || (_focusTile?.DesktopAspect ?? 0) == 0)) &&
                (readSource || tile.DesktopAspectGeneration != tile.Console.ConnectionGeneration))
            {
                tile.DesktopAspectGeneration = tile.Console.ConnectionGeneration;
                var pixels = tile.Console.ReadRemoteDesktopPixels();
                if (pixels is not (> 0 and <= 32768, > 0 and <= 32768)) pixels = default;
                if (tile.DesktopPixels != pixels)
                {
                    pixelsChanged = true;
                    tile.DesktopPixels = pixels;
                }
            }
            tile.AspectViewport.SetAspect(tiledLock ? tile.DesktopAspect : 0, default);
        }

        BtnLockViewportAspect.Visibility = ShowsRdpViewport && !native ? Visibility.Visible : Visibility.Collapsed;
        RefreshNativeScaleControls(native);
        BtnLockViewportAspect.IsChecked = ViewportAspectRequested;
        var focusedPixels = native
            ?ActiveNativeRaster is {} raster ? ((int Width,int Height))(raster.Width,raster.Height):default
            :_focusTile?.DesktopPixels??default;
        bool hasSize = active && (focusedPixels.Width > 0 ||
            (tiled && _tiles.Any(tile => tile.DesktopAspect > 0 && tile.Console.IsConnected)));
        BtnLockViewportAspect.IsEnabled = ViewportAspectRequested || hasSize;
        string scope = tiled ? "各画面按自己的远程桌面比例缩放" : "按远程桌面比例缩放画面";
        string help = focusedPixels.Width > 0
            ? $"{scope}（{focusedPixels.Width} × {focusedPixels.Height} 像素）"
            : hasSize ? scope
            : _focusTile?.Console.IsConnected == true ? "当前连接未提供远程桌面尺寸" : "正在等待远程桌面尺寸";
        if (BtnLockViewportAspect.ToolTip as string != help)
        {
            BtnLockViewportAspect.ToolTip = help;
            AutomationProperties.SetHelpText(BtnLockViewportAspect, help);
        }
        ViewportAspect.SetAspect(gpuFitsSurface ? 0 : LockedViewportRatio, ViewportFrameInsets());
        if (readSource && pixelsChanged && tiledLock) ApplyLayout();
    }

    private Size ViewportFrameInsets()
    {
        var outer = ViewportFrame.BorderThickness;
        var tile = _focusTile?.Chrome.BorderThickness ?? default;
        return new Size(outer.Left + outer.Right + tile.Left + tile.Right,
            outer.Top + outer.Bottom + tile.Top + tile.Bottom);
    }

    internal Size GetViewportInsets(double proposedWindowWidth, int currentWindowWidth, int currentWindowHeight,
        DpiScale dpi)
    {
        double pageWidth = Math.Max(1, ActualWidth + (proposedWindowWidth - currentWindowWidth) / dpi.DpiScaleX);
        double toolbarHeight = TopBar.ActualHeight + TopBar.Margin.Top + TopBar.Margin.Bottom;
        // Let the actual toolbar remeasure its wrapped rows for the proposed width.
        TopBar.Measure(new Size(pageWidth, double.PositiveInfinity));
        double toolbarDelta = TopBar.DesiredSize.Height - toolbarHeight;
        var frame = ViewportFrameInsets();
        return new Size(
            Math.Max(0, currentWindowWidth - (ViewportAspect.ActualWidth - frame.Width) * dpi.DpiScaleX),
            Math.Max(0, currentWindowHeight - (ViewportAspect.ActualHeight - frame.Height - toolbarDelta) * dpi.DpiScaleY));
    }

    private void BtnLockViewportAspect_Changed(object sender, RoutedEventArgs e)
    {
        bool requested = BtnLockViewportAspect.IsChecked == true;
        if (App.Config.Settings.RdpLockSingleViewportAspect == requested) return;
        App.Config.Settings.RdpLockSingleViewportAspect = requested;
        ConfigStore.Save(App.Config);
        // Read every participating source before the first locked tiled layout.
        RefreshViewportAspect(readSource: requested);
        if (CurrentLayoutMode != ConsoleLayoutMode.Single) ApplyLayout();
    }
}
