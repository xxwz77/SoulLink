using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Controls;

public sealed class DesktopArtwork : FrameworkElement
{
    private DesktopMotionLayer? _motion;
    private FrameworkElement? _moonSpark;
    private long _lastInput;
    private bool _paused;
    private Window? _window;

    internal void AttachMotion(DesktopMotionLayer layer, FrameworkElement moonSpark)
    {
        _motion = layer;
        _moonSpark = moonSpark;
        layer.Source = this;
    }

    internal void WakeMotion()
    {
        _lastInput = Environment.TickCount64;
        if (_paused) SyncAnimation();
    }

    private IDisposable? _renderClock;
    private int _framesPerSecond;
    private const int FullMotionFps = 60, LightMotionFps = 30, MoonMotionFps = 8;
    private DesktopPalette? _palette;
    private BitmapSource? _sceneStill;
    private int _stillWidth;
    private BitmapSource? _portrait;
    private DesktopPortraitArt? _portraitScene;
    private double _seconds;
    private bool _pageActive = true;
    private bool _remoteViewVisible;
    private bool _onBatteryOrSaver;
    internal bool PowerConstrained => _onBatteryOrSaver;

    public DesktopArtwork()
    {
        IsHitTestVisible = false;
        Focusable = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => SyncAnimation();
    }

    public string Region { get; set; } = "Header";
    public string? ThemeId { get; set; }

    public bool PageActive
    {
        get => _pageActive;
        set
        {
            if (_pageActive == value) return;
            _pageActive = value;
            if (!value) DropArtwork();
            Refresh();
        }
    }

    private DesktopPalette Palette => DesktopPalette.Find(ThemeId) ?? ThemeManager.Palette;

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (Region == "Base")
        {
            ThemeManager.AppearanceChanged += Refresh;
            SystemParameters.StaticPropertyChanged += SystemEffectChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged += PowerModeChanged;
            ReadPowerMode();
            _window = Window.GetWindow(this);
            if (_window != null)
            {
                _window.Activated += WindowActivityChanged;
                _window.Deactivated += WindowActivityChanged;
                _window.StateChanged += WindowActivityChanged;
            }
        }
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        ThemeManager.AppearanceChanged -= Refresh;
        SystemParameters.StaticPropertyChanged -= SystemEffectChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerModeChanged;
        if (_window != null)
        {
            _window.Activated -= WindowActivityChanged;
            _window.Deactivated -= WindowActivityChanged;
            _window.StateChanged -= WindowActivityChanged;
        }
        _window = null;
        SyncAnimation();
        DropArtwork();
    }

    private void WindowActivityChanged(object? sender, EventArgs args) => SyncAnimation();

    private void PowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs args)
    {
        if (args.Mode == Microsoft.Win32.PowerModes.Suspend || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoaded) return;
            bool previous = _onBatteryOrSaver;
            ReadPowerMode();
            if (previous == _onBatteryOrSaver) return;
            SyncAnimation();
            InvalidateVisual();
        });
    }

    private void ReadPowerMode() => _onBatteryOrSaver =
        GetSystemPowerStatus(out var power) && (power.AcLine == 0 || power.Saver == 1);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        internal byte AcLine, BatteryFlag, BatteryPercent, Saver;
        internal uint RemainingSeconds, FullSeconds;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    private void SystemEffectChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) SyncAnimation();
    }

    private void Refresh()
    {
        DesktopPalette palette = Palette;
        if (_palette != palette)
        {
            DropArtwork();
            _palette = palette;
            _seconds = 0;
        }
        InvalidateVisual();
        _motion?.InvalidateVisual();
        SyncAnimation();
    }

    private void DropArtwork()
    {
        _sceneStill = null;
        _stillWidth = 0;
        _portrait = null;
        _portraitScene = null;
    }

    internal void SetRemoteViewVisible(bool visible)
    {
        if (_remoteViewVisible == visible) return;
        _remoteViewVisible = visible;
        SyncAnimation();
    }

    private void SyncAnimation()
    {
        _paused = false;
        _lastInput = Environment.TickCount64;
        int frames = 0;
        if (Region == "Base" && PageActive && !_remoteViewVisible && IsLoaded && IsVisible &&
            (Palette.IsPortrait || Palette.IsFeatured) && !Palette.IsPoster && !Palette.IsPlain &&
            App.Config?.Settings.DesktopGlassMotion != false &&
            DesktopPageRefresh.For(_window) == DesktopDisplay.Focused &&
            !_onBatteryOrSaver && !ThemeManager.AnimationsDisabled)
        {
            frames = Palette.IsMoon ? MoonMotionFps :
                App.Config?.Settings.EffectTier == AppSettings.EffectTierLevel.High ? FullMotionFps : LightMotionFps;
        }
        if (frames == _framesPerSecond && (frames == 0 || _renderClock != null)) return;
        _renderClock?.Dispose();
        if (_framesPerSecond == MoonMotionFps) MoonArt.ResetMotion(_moonSpark);
        _framesPerSecond = frames;
        _motion?.InvalidateVisual();
        _renderClock = frames == 0 ? null : TickHub.RegisterVisualFrames(frames, elapsed =>
        {
            bool idle = Environment.TickCount64 - _lastInput > (frames == FullMotionFps ? 4200 : 2300);
            // The Moon brand keeps one tiny glint. Full-size illustrations still rest when idle.
            if (idle && frames != MoonMotionFps)
            {
                _renderClock?.Dispose();
                _renderClock = null;
                _paused = true;
                return;
            }
            if (!NativeRdpWindowVisibility.CanPresent(this))
            {
                if (frames == MoonMotionFps && MoonArt.MotionActive) MoonArt.ResetMotion(_moonSpark);
                return;
            }
            _seconds += Math.Clamp(elapsed.TotalSeconds, 0, .19);
            if (frames == MoonMotionFps) MoonArt.Advance(_seconds, _moonSpark, idle);
            else _motion?.DrawFrame();
        });
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (Region is not ("Base" or "Preview") || RenderSize.Width < 1 || RenderSize.Height < 1) return;
        var bounds = new Rect(RenderSize);
        DesktopPalette palette = Palette;
        drawing.PushClip(new RectangleGeometry(bounds));
        drawing.DrawRectangle(DesktopPortraitArt.Ink(palette.Base), null, bounds);

        if (Region == "Preview")
        {
            if (palette.IsMoon)
            {
                MoonArt.DrawPreview(drawing, palette, bounds);
                drawing.Pop();
                return;
            }
            BitmapSource? preview = DesktopThemeArt.Preview(palette);
            if (preview != null && palette.IsPoster)
                DrawPoster(drawing, bounds, preview, palette.Id);
            else if (preview != null)
                drawing.DrawImage(preview, Cover(bounds, (double)preview.PixelWidth / preview.PixelHeight,
                    palette.IsPortrait ? .5 : palette.IsBanner ? .81 : .66));
        }
        else if (PageActive && !palette.IsPlain)
        {
            if (palette.IsPoster)
            {
                _portrait ??= DesktopThemeArt.Portrait(palette.Id);
                if (_portrait != null) DrawPoster(drawing, bounds, _portrait, palette.Id);
            }
            else if (palette.IsPortrait) DrawPortrait(drawing, palette, bounds);
            else if (!palette.IsBanner && !palette.IsMoon) DrawStill(drawing, palette, bounds);
        }
        drawing.Pop();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    private static void DrawPoster(DrawingContext dc, Rect bounds, BitmapSource image, string id)
    {
        // A little of the plain red margin can be moved out of frame, never the lettering.
        bool photo = id == "P7";
        double fit = Math.Min(bounds.Width / image.PixelWidth, bounds.Height / image.PixelHeight);
        double scale = photo ? fit : Math.Min(fit * 1.18,
            Math.Min(bounds.Width * 1.28 / image.PixelWidth, bounds.Height * 1.09 / image.PixelHeight));
        double w = image.PixelWidth * scale, h = image.PixelHeight * scale;
        var frame = new Rect((bounds.Width-w)/2, (bounds.Height-h)/2, w, h);
        bool gapX = frame.Left > .5, gapY = frame.Top > .5;
        if (gapX || gapY)
        {
            var ambient = new TransformedBitmap(image, new ScaleTransform(18d / image.PixelWidth, 12d / image.PixelHeight));
            ambient.Freeze();
            dc.DrawImage(ambient, bounds);
            dc.PushOpacityMask(DesktopPortraitArt.FadeMask(gapX, photo ? .095 : .14, photo ? .058 : .14));
        }
        dc.DrawImage(image, frame);
        if (gapX || gapY) dc.Pop();
    }

    private void DrawPortrait(DrawingContext drawing, DesktopPalette palette, Rect bounds)
    {
        _portrait ??= DesktopThemeArt.Portrait(palette.Id);
        if (_portrait == null) return;
        if (_portraitScene == null || _portraitScene.Size != bounds.Size)
            _portraitScene = new DesktopPortraitArt(palette.Id, _portrait, bounds.Size);
        _portraitScene.DrawStill(drawing);
    }

    private void DrawStill(DrawingContext drawing, DesktopPalette palette, Rect bounds)
    {
        int targetWidth = Math.Max(320, (int)Math.Ceiling(bounds.Width * VisualTreeHelper.GetDpi(this).DpiScaleX / 320) * 320);
        int decodeWidth = Math.Min(1672, targetWidth);
        if (_sceneStill == null || _stillWidth != decodeWidth)
        {
            _sceneStill = DesktopThemeArt.Still(palette.Id, decodeWidth);
            _stillWidth = decodeWidth;
        }
        if (_sceneStill == null) return;
        double aspect = (double)_sceneStill.PixelWidth / _sceneStill.PixelHeight;
        var mural = Cover(bounds, aspect, .66);
        drawing.DrawImage(_sceneStill, mural);
    }

    internal void DrawMotion(DrawingContext drawing)
    {
        if (_framesPerSecond == 0 || !PageActive || _remoteViewVisible || _palette == null) return;
        if (_portraitScene != null)
            _portraitScene.DrawMotion(drawing, _seconds + 2.65);
        else if (_sceneStill != null && _palette.IsFeatured)
        {
            double aspect = (double)_sceneStill.PixelWidth / _sceneStill.PixelHeight;
            IllustrationMotion.Draw(drawing, _palette.Id, Cover(new Rect(RenderSize), aspect, .66), _seconds, _framesPerSecond == FullMotionFps);
        }
    }

    private static Rect Cover(Rect bounds, double aspect, double anchorX)
    {
        double width = Math.Max(bounds.Width, bounds.Height * aspect);
        double height = width / aspect;
        return new Rect(bounds.X + (bounds.Width - width) * anchorX,
            bounds.Y + (bounds.Height - height) * .5, width, height);
    }

}

// Intentionally a sibling of the source used by the frost VisualBrush.
public sealed class DesktopMotionLayer : FrameworkElement
{
    private readonly DrawingVisual _frame = new();

    public DesktopMotionLayer() => AddVisualChild(_frame);
    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _frame : throw new ArgumentOutOfRangeException(nameof(index));
    internal DesktopArtwork? Source { get; set; }

    // Update the overlay without invalidating arrange on every animation tick.
    internal void DrawFrame()
    {
        using var dc = _frame.RenderOpen();
        Source?.DrawMotion(dc);
    }

    protected override void OnRender(DrawingContext drawing) => DrawFrame();
}
