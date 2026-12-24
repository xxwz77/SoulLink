using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Views;

public partial class MainWindow
{
    private readonly BlurEffect _backdropFrost = new() { RenderingBias = RenderingBias.Performance };
    private readonly GlassReliefCache _glassReliefCache = new();
    private readonly List<GlassReliefCache.Plate> _glassPlates = new();

    internal void RefreshGlassAppearance()
    {
        if (!AllowGlassMotion) GlassResponseLayer.Clear();
        var settings = App.Config?.Settings;
        int radius = ThemeManager.Palette.IsPlain || ThemeManager.Palette.IsBanner || ThemeManager.Palette.IsMoon ? 0 : settings?.GlassFrost ?? 0;
        if (radius == 0 || RenderCapability.Tier == 0)
        {
            FrostedArtwork.Visibility = Visibility.Collapsed;
            FrostSource.Effect = null;
        }
        else
        {
            _backdropFrost.Radius = radius * 2.25 * VisualTreeHelper.GetDpi(Backdrop).DpiScaleX;
            if (FrostSource.Effect != _backdropFrost) FrostSource.Effect = _backdropFrost;
        }
        QueueGlassClip();
        if (settings?.DesktopClickParticles != true || ThemeManager.AnimationsDisabled)
            ClickEffects.Clear();
    }

    // One shared blur pass behind visible glass. Avoid live per-card brushes and layout polling.
    private bool _glassQueued;

    private static bool IsGlassPlate(DependencyObject node) =>
        node is FrameworkElement { ActualWidth: > 110, ActualHeight: > 30 } &&
        (node is Border { Background: { } background } &&
            System.Windows.Data.BindingOperations.IsDataBound(background, Brush.OpacityProperty) ||
         node is Button { Tag: "glass-rollup" });

    private void OnGlassScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer { ActualHeight: > 200 } viewer) return;
        if (e.ExtentWidthChange != 0 || e.ExtentHeightChange != 0 || e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0)
        {
            QueueGlassClip();
            return;
        }
        if (e.HorizontalChange == 0 && e.VerticalChange == 0) return;

        // The glass covers the card or list's outer bounds. Scrolling within it only moves its contents.
        for (DependencyObject? parent = VisualTreeHelper.GetParent(viewer); parent != null && parent != PageHost;
             parent = VisualTreeHelper.GetParent(parent))
            if (IsGlassPlate(parent) || parent is ItemsControl and not TabControl) return;
        QueueGlassClip();
    }

    private void QueueGlassClip()
    {
        if (_glassQueued || !IsLoaded) return;
        _glassQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new System.Action(() =>
        {
            _glassQueued = false;
            if (!IsLoaded) return;
            var palette = ThemeManager.Palette;
            if (_chromeFullscreen || !PageHost.IsVisible || palette.IsPlain || palette.IsMoon ||
                Backdrop.ActualWidth < 1 || Backdrop.ActualHeight < 1)
            {
                if (GlassRelief.Fill != null)
                {
                    GlassResponseLayer.Clear();
                    GlassResponseLayer.Surface = null;
                    GlassRelief.Fill = null;
                    FrostedArtwork.Clip = null;
                    _glassReliefCache.ClearScene();
                }
                FrostedArtwork.Visibility = Visibility.Collapsed;
                return;
            }
            _glassPlates.Clear();
            int pattern = 0;
            var pageRect = PageHost.TransformToVisual(Backdrop).TransformBounds(new Rect(PageHost.RenderSize));
            void Visit(DependencyObject node, int depth)
            {
                if (depth > 20 || node is not UIElement { IsVisible: true } element ||
                    node is TextBlock or TextBoxBase or PasswordBox or System.Windows.Interop.HwndHost) return;
                if (node is FrameworkElement box && IsGlassPlate(node))
                {
                    var corners = node is Border border ? border.CornerRadius :
                        (CornerRadius)FindResource("DesktopCardRadius");
                    var rect = box.TransformToVisual(Backdrop).TransformBounds(new Rect(box.RenderSize));
                    if (!rect.IntersectsWith(pageRect)) return;
                    _glassPlates.Add(new(rect, corners.TopLeft, pattern++ % 3, corners));
                    return;
                }
                if (node is ItemsControl and not TabControl) return;
                int count = VisualTreeHelper.GetChildrenCount(element);
                for (int i = 0; i < count; i++) Visit(VisualTreeHelper.GetChild(element, i), depth + 1);
            }
            if (NavRailSurface.IsVisible && !_navDockedInOverlay && NavRailSurface.ActualHeight > 0)
            {
                var rail = NavRailSurface.TransformToVisual(Backdrop).TransformBounds(new Rect(NavRailSurface.RenderSize));
                _glassPlates.Add(new(rail, 17, -1));
            }
            Visit(PageHost, 0);
            var scene = _glassReliefCache.Compose(palette, new Rect(Backdrop.RenderSize), pageRect, _glassPlates);
            if (!ReferenceEquals(GlassRelief.Fill, scene.Brush))
            {
                GlassRelief.Fill = scene.Brush;
                FrostedArtwork.Clip = scene.Mask;
                GlassResponseLayer.Surface = scene.Mask;
            }
            FrostedArtwork.Visibility = FrostSource.Effect != null && scene.Mask.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }));
    }

    private bool AllowGlassMotion => IsLoaded && !_chromeFullscreen && _activePage != "console" &&
        App.Config?.Settings.DesktopGlassMotion == true && !ThemeManager.AnimationsDisabled && RenderCapability.Tier != 0;

    // Never rasterize the outgoing page on the UI thread. Only animate the incoming visual.
    internal void RevealSection(UIElement content)
    {
        QueueGlassClip();
        if (!AllowGlassMotion || !IsActive) return;
        Backdrop.WakeMotion();
        bool high = App.Config.Settings.EffectTier == Models.AppSettings.EffectTierLevel.High;
        var time = new Duration(System.TimeSpan.FromMilliseconds(high ? 175 : 125));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(.42, 1, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        content.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        if (!high || content.RenderTransform != Transform.Identity &&
            content.RenderTransform is not TranslateTransform { IsFrozen: false }) return;
        var offset = new TranslateTransform();
        content.RenderTransform = offset;
        var rise = new DoubleAnimation(7, 0, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        rise.Completed += (_, _) => QueueGlassClip();
        offset.BeginAnimation(TranslateTransform.YProperty, rise);
    }

    private void RootLayer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (AllowGlassMotion)
        {
            Backdrop.WakeMotion();
            GlassResponseLayer.Press(e.GetPosition(GlassResponseLayer));
        }
        if (_chromeFullscreen || ConsoleView.ViewPage.IsVisible || ThemeManager.AnimationsDisabled ||
            (ThemeManager.Palette.IsMoon && (!IsActive || Backdrop.PowerConstrained)) ||
            App.Config?.Settings.DesktopClickParticles != true || !IsClickEffectTarget(e.OriginalSource as DependencyObject)) return;
        ClickEffects.Play(e.GetPosition(ClickEffects), ThemeManager.Palette);
    }

    private static bool IsClickEffectTarget(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ButtonBase or ListBoxItem or TabItem or ComboBox)
                return source is UIElement { IsEnabled: true };
            if (source is ScrollBar or TextBoxBase or PasswordBox or Thumb) return false;
            source = source switch
            {
                Visual or Visual3D => VisualTreeHelper.GetParent(source),
                FrameworkContentElement content => content.Parent,
                _ => LogicalTreeHelper.GetParent(source),
            };
        }
        return false;
    }
}
