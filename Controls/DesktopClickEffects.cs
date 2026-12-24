using System;
using System.Windows;
using System.Windows.Media;
using System.Diagnostics;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Controls;

public sealed class DesktopClickEffects : FrameworkElement
{
    private enum Shape { Star, Pixel, Water, Petal, Firefly, Moon }
    private static readonly Geometry Star = Freeze(Geometry.Parse("M 0,-1 L .25,-.25 1,0 .25,.25 0,1 -.25,.25 -1,0 -.25,-.25 Z"));
    private static readonly Geometry Petal = Freeze(Geometry.Parse("M -1,.7 C -.96,-.62 -.06,-1.2 1,-.7 C .9,.5 .09,1.2 -1,.7 Z"));

    private readonly VisualCollection _bursts;

    public DesktopClickEffects()
    {
        _bursts = new VisualCollection(this);
        Focusable = false;
        IsHitTestVisible = false;
        ClipToBounds = true;
        Unloaded += (_, _) => Clear();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Clear(); };
    }

    protected override int VisualChildrenCount => _bursts.Count;
    protected override Visual GetVisualChild(int index) => _bursts[index];

    internal void Play(Point position, DesktopPalette palette)
    {
        if (!IsLoaded || !IsVisible) return;
        var shape = palette.Id switch
        {
            "sea" or "L5" or "L6" or "P3" => Shape.Water,
            "berry" or "L1" or "L2" or "L7" or "D2" or "P2" or "P4" or "P5" => Shape.Petal,
            "L3" or "L4" or "D3" or "D5" or "D6" or "D7" => Shape.Pixel,
            "D8" => Shape.Firefly,
            "moon-light" or "moon-dark" => Shape.Moon,
            _ => Shape.Star
        };

        if (_bursts.Count == 2) ((Burst)_bursts[0]).Stop();
        _bursts.Add(new Burst(this, position, shape, palette.Accent));
    }

    internal void Clear()
    {
        while (_bursts.Count != 0) ((Burst)_bursts[0]).Stop();
    }

    // Share the artwork cadence. Keep the drawings local to the click so
    // the full-window overlay never needs a layout/render pass on animation frames.
    private sealed class Burst : ContainerVisual
    {
        private readonly DesktopClickEffects _owner;
        private readonly Shape _shape;
        private readonly Particle _ring;
        private readonly Particle? _echo;
        private readonly Particle[] _sparks = new Particle[8];
        private readonly IDisposable _frames;
        private readonly long _started = Stopwatch.GetTimestamp();

        internal Burst(DesktopClickEffects owner, Point position, Shape shape, Color accent)
        {
            _owner = owner;
            _shape = shape;
            Offset = (Vector)position;
            _ring = new Particle(this, DesktopPalette.Mix(accent, Colors.White, .38));
            if (shape == Shape.Water) _echo = new Particle(this, DesktopPalette.Mix(accent, Colors.White, .75));
            for (int index = 0; index < _sparks.Length; index++)
            {
                var tint = index % 3 == 0 ? accent : DesktopPalette.Mix(accent, Colors.White, index % 3 == 1 ? .45 : .76);
                if (shape == Shape.Moon && index % 2 == 0) tint = Color.FromRgb(245, 195, 114);
                _sparks[index] = new Particle(this, tint, shape, index);
            }

            _frames = TickHub.RegisterVisualFrames(shape == Shape.Moon ? 24 : 60, Advance);
            Draw(0);
        }

        private void Advance(TimeSpan delta)
        {
            var time = Stopwatch.GetElapsedTime(_started);
            if (time.TotalSeconds >= .60 ||
                (_shape == Shape.Moon && (!ThemeManager.Palette.IsMoon || !NativeRdpWindowVisibility.CanPresent(_owner))) ||
                DesktopPageRefresh.For(Window.GetWindow(_owner)) != DesktopDisplay.Focused ||
                ThemeManager.AnimationsDisabled || App.Config?.Settings.DesktopClickParticles != true)
            {
                Stop();
                return;
            }
            Draw(time.TotalSeconds);
        }

        internal void Stop()
        {
            _frames.Dispose();
            _owner._bursts.Remove(this);
        }

        private void Draw(double seconds)
        {
            _ring.DrawRing(seconds);
            _echo?.DrawRing(seconds - .065);
            foreach (var spark in _sparks) spark.DrawSpark(seconds, _shape);
        }
    }

    private sealed class Particle : DrawingVisual
    {
        private readonly EllipseGeometry? _circle;
        private readonly MatrixTransform? _transform;
        private readonly Vector _direction;
        private readonly double _size, _lifetime, _rotation;

        internal Particle(Burst burst, Color tint, Shape? shape = null, int index = 0)
        {
            burst.Children.Add(this);
            var ink = Freeze(new SolidColorBrush(tint));
            using var drawing = RenderOpen();
            if (shape is null or Shape.Water)
            {
                // Animate the radii directly to keep the stroke at .9 DIP for every size.
                _circle = new EllipseGeometry();
                var fill = shape == Shape.Water ? Freeze(new SolidColorBrush(DesktopPalette.WithAlpha(tint, 71))) : null;
                drawing.DrawGeometry(fill, Freeze(new Pen(ink, .9)), _circle);
                if (shape == null) return;
            }
            else
            {
                Transform = _transform = new MatrixTransform();
                switch (shape)
                {
                    case Shape.Pixel:
                        drawing.DrawRectangle(ink, null, new Rect(-1, -1, 2, 2));
                        break;
                    case Shape.Firefly:
                        drawing.DrawEllipse(Freeze(new SolidColorBrush(DesktopPalette.WithAlpha(tint, 77))), null, default, 1.6, 1.6);
                        drawing.DrawEllipse(ink, null, default, .65, .65);
                        break;
                    default:
                        drawing.DrawGeometry(ink, null, shape == Shape.Petal ? Petal : Star);
                        break;
                }
            }

            var random = Random.Shared;
            double angle = index * Math.PI / 4 + .12 + random.NextDouble() * .38;
            double radius = 22 + random.NextDouble() * 30;
            _direction = new Vector(Math.Cos(angle) * radius, Math.Sin(angle) * radius - 9);
            _size = 2.2 + random.NextDouble() * (shape is Shape.Star or Shape.Moon ? 4 : 2.9);
            _lifetime = .38 + random.NextDouble() * .21;
            _rotation = shape is Shape.Petal or Shape.Star or Shape.Moon ? 90 + index * 33 : 0;
        }

        internal void DrawRing(double seconds)
        {
            double elapsed = seconds / .37;
            if (elapsed is < 0 or >= 1) { Opacity = 0; return; }
            _circle!.RadiusX = _circle.RadiusY = 7 + 36 * (1 - (1 - elapsed) * (1 - elapsed));
            Opacity = .68 * (1 - elapsed);
        }

        internal void DrawSpark(double seconds, Shape shape)
        {
            double progress = seconds / _lifetime;
            if (progress >= 1) { Opacity = 0; return; }
            double remaining = 1 - progress;
            Offset = _direction * (1 - remaining * remaining * remaining) +
                new Vector(0, (shape == Shape.Petal ? 12 : -4) * progress * progress);
            Opacity = Math.Min(1, progress * 12) * Math.Pow(remaining, .65);
            double size = _size * (1 - .7 * progress);
            if (_circle != null) _circle.RadiusX = _circle.RadiusY = size;
            else
            {
                var matrix = Matrix.Identity;
                matrix.Scale(size, size);
                if (_rotation != 0) matrix.Rotate(_rotation * progress);
                _transform!.Matrix = matrix;
            }
        }
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
