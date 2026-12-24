using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace SoulLink.Views;

/// <summary>Standalone sign-in artwork only. No dependency on a desktop session or the remote viewer.</summary>
internal sealed class StandaloneMoonStage : Grid
{
    private readonly Window _owner;
    private readonly Image _scene = new() { Stretch = Stretch.UniformToFill };
    private readonly Image _girl = new() { Width = 408, Height = 408 };
    private readonly Image _pendant = new()
    {
        Width = 58, Height = 82, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(20, -7, 0, 0)
    };
    private readonly Viewbox _portrait = new() { MaxHeight = 650, Stretch = Stretch.Uniform };
    private readonly TranslateTransform _lift = new();
    private readonly Func<string, ImageSource?> _art;
    private readonly bool _remote;
    private bool _still;

    internal StandaloneMoonStage(Window owner, bool remote, string version, Func<string, ImageSource?> art)
    {
        _owner = owner;
        _remote = remote;
        _art = art;
        IsHitTestVisible = false;
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;
        _scene.OpacityMask = new LinearGradientBrush(Colors.White, Colors.Transparent, 0);
        Children.Add(_scene);
        var rings = new Grid { Width = 540, Height = 540 };
        var rule = new SolidColorBrush(Color.FromArgb(115, 255, 228, 192));
        rings.Children.Add(new Ellipse { Stroke = rule, Margin = new Thickness(17) });
        rings.Children.Add(new Ellipse { Stroke = Brushes.White, Opacity = .34 });
        var stars = Geometry.Parse("M81,108 l2,6 6,2 -6,2 -2,6 -2,-6 -6,-2 6,-2 Z M439,84 l2,5 5,2 -5,2 -2,5 -2,-5 -5,-2 5,-2 Z M55,309 l3,7 7,3 -7,3 -3,7 -3,-7 -7,-3 7,-3 Z M482,348 l2,6 6,2 -6,2 -2,6 -2,-6 -6,-2 6,-2 Z");
        rings.Children.Add(new Path { Data = stars, Fill = Brushes.White, Opacity = .84 });
        var artStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _girl.RenderTransform = _lift;
        artStack.Children.Add(_girl);
        artStack.Children.Add(new TextBlock
        {
            Text = remote ? "✦  远控客户端  ✦" : "✦  联机狗粮  ✦", FontSize = 30,
            FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center
        });
        artStack.Children.Add(new TextBlock
        {
            Text = $"SoulLink   ·   v{version}", FontSize = 15, Opacity = .82,
            Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center
        });
        rings.Children.Add(artStack);
        _portrait.Child = rings;
        Children.Add(_portrait);
        Children.Add(_pendant);
        // Only short, event-driven motion. No idle clock or subscription to rendering frames.
        IsVisibleChanged += (_, _) => RefreshMotion();
        owner.Activated += (_, _) => RefreshMotion();
        owner.Deactivated += (_, _) => StopMotion();
        owner.StateChanged += (_, _) => RefreshMotion();
        owner.Closed += (_, _) => StopMotion();
        owner.PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (IsVisible && CanAnimate()) Lift(-7, 190);
        };
    }

    internal void SetAppearance(bool moon, bool dark, bool still)
    {
        _still = still;
        if (moon)
        {
            Background = dark
                ? new LinearGradientBrush(Color.FromRgb(100, 81, 122), Color.FromRgb(30, 26, 58), 20)
                : new LinearGradientBrush(Color.FromRgb(250, 228, 246), Color.FromRgb(245, 241, 255), 20);
            _scene.Opacity = dark ? .32 : .61;
            _scene.Source ??= _art(_remote ? "scene0" : "scene2");
            _girl.Source ??= _art(_remote ? "girl0" : "girl2");
            _pendant.Source ??= _art("pendant");
            Visibility = Visibility.Visible;
        }
        else
        {
            Visibility = Visibility.Collapsed;
            _scene.Source = _girl.Source = _pendant.Source = null;
        }
        RefreshMotion();
    }

    // Leave the form, status text and draggable controls outside the illustration's layout slot.
    internal void SetSlot(double left, double top, double right)
    {
        _portrait.Margin = new Thickness(left + 18, top + 12, right + 18, 18);
        _pendant.Margin = new Thickness(left + 20, top - 7, 0, 0);
        _pendant.Visibility = ActualWidth - left - right >= 400 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool CanAnimate() => !_still && _owner.IsActive && _owner.WindowState != WindowState.Minimized
        && SystemParameters.ClientAreaAnimation && Environment.GetEnvironmentVariable("SOULLINK_NOANIM") != "1"
        && GetSystemPowerStatus(out var power) && power.AcLineStatus == 1 && power.SystemStatusFlag == 0;

    private void RefreshMotion()
    {
        if (IsVisible && CanAnimate()) Lift(-4, 620);
        else StopMotion();
    }

    private void Lift(double offset, double milliseconds)
    {
        var motion = new DoubleAnimation(0, offset, TimeSpan.FromMilliseconds(milliseconds))
        {
            AutoReverse = true, FillBehavior = FillBehavior.Stop,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Timeline.SetDesiredFrameRate(motion, 20);
        _lift.BeginAnimation(TranslateTransform.YProperty, motion);
    }

    private void StopMotion() => _lift.BeginAnimation(TranslateTransform.YProperty, null);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        internal byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        internal uint BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    internal static Grid GoldFrame()
    {
        var grid = new Grid { Margin = new Thickness(6), IsHitTestVisible = false };
        var gold = new SolidColorBrush(Color.FromArgb(205, 219, 160, 83));
        gold.Freeze();
        var corner = Geometry.Parse("M0,38 V16 Q0,0 16,0 H38 M0,26 Q5,11 18,9 Q10,20 8,13 Q5,4 26,0 M3,7 L7,3 11,7 7,11 Z");
        corner.Freeze();
        foreach (int x in new[] { 1, -1 })
        foreach (int y in new[] { 1, -1 })
            grid.Children.Add(new Path
            {
                Data = corner, Stroke = gold, StrokeThickness = .9,
                HorizontalAlignment = x == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = y == 1 ? VerticalAlignment.Top : VerticalAlignment.Bottom,
                RenderTransformOrigin = new Point(.5, .5), RenderTransform = new ScaleTransform(x, y)
            });
        grid.Children.Add(new Path
        {
            Data = Geometry.Parse("M0,4 H28 L34,0 40,4 34,8 28,4 M40,4 H68"), Stroke = gold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom
        });
        return grid;
    }
}
