using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Controls;

// A single transient light pass below the controls. Input is always handled by the original controls.
public sealed class GlassResponse : FrameworkElement
{
    private readonly DrawingVisual _light = new() { Opacity = 0 };
    private readonly ScaleTransform _scale = new();
    private DesktopPalette? _palette;
    private IDisposable? _frames;
    private Point _target, _position;
    private double _strength, _radius = 1, _speed;
    private long _moved;
    private bool _down;

    internal Geometry? Surface
    {
        get => Clip;
        set
        {
            Clip = value;
            if (value == null) Clear();
        }
    }

    public GlassResponse()
    {
        IsHitTestVisible = false;
        _light.Transform = _scale;
        AddVisualChild(_light);
        Unloaded += (_, _) => Clear();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Clear(); };
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _light : throw new ArgumentOutOfRangeException(nameof(index));

    internal void Follow(Point point)
    {
        if (!IsVisible || Surface == null) return;
        if (_frames == null || _strength < .005) _position = point;
        _target = point;
        _moved = Stopwatch.GetTimestamp();
        _frames ??= TickHub.RegisterVisualFrames(60, Tick);
    }

    internal void Press(Point point)
    {
        Follow(point);
        if (_frames == null) return;
        _down = true;
        _strength = .92;
        Present();
    }

    internal void Release()
    {
        if (!_down) return;
        _down = false;
        _speed = 3.4;
        _moved = Stopwatch.GetTimestamp();
    }

    internal void Clear()
    {
        _frames?.Dispose();
        _frames = null;
        _strength = _speed = 0;
        _radius = 1;
        _moved = 0;
        _down = false;
        _light.Opacity = 0;
    }

    private void Tick(TimeSpan delta)
    {
        double dt = Math.Clamp(delta.TotalSeconds, .005, .05);
        double idle = Stopwatch.GetElapsedTime(_moved).TotalSeconds;
        if (!IsVisible || DesktopPageRefresh.For(Window.GetWindow(this)) != DesktopDisplay.Focused ||
            ThemeManager.AnimationsDisabled || App.Config?.Settings.DesktopGlassMotion != true ||
            idle > .85) { Clear(); return; }
        _position += (_target - _position) * (1 - Math.Exp(-dt * 16));
        _strength += ((_down ? 1 : idle < .42 ? .61 : 0) - _strength) * (1 - Math.Exp(-dt * 7));
        _speed += ((_down ? .54 : 1) - _radius) * 192 * dt;
        _speed *= Math.Exp(-dt * 12);
        _radius += _speed * dt;
        Present();
    }

    private void Present()
    {
        // Keep the glass mask in window coordinates. Only the light moves and scales.
        var palette = ThemeManager.Palette;
        if (!ReferenceEquals(_palette, palette))
        {
            Color tone = DesktopPalette.Mix(palette.Accent, Colors.White, palette.Dark ? .53 : .68);
            var glow = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute, Center = default, GradientOrigin = default,
                RadiusX = 178, RadiusY = 126,
                GradientStops = { new(Colors.White, 0), new(tone, .3), new(DesktopPalette.WithAlpha(palette.Accent, 0), 1) }
            };
            glow.Freeze();
            using var drawing = _light.RenderOpen();
            drawing.DrawEllipse(glow, null, default, glow.RadiusX, glow.RadiusY);
            _palette = palette;
        }

        _light.Offset = (Vector)_position;
        _scale.ScaleX = _scale.ScaleY = _radius;
        _light.Opacity = _strength < .01 ? 0 : .26 * _strength;
    }
}
