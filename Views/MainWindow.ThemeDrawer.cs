using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Views;

public partial class MainWindow
{
    private ThemeDrawer? _drawer;
    private bool _previewingTheme;
    private Thickness _priorShellMargin;
    private bool _previewCards;

    private void PreviousPalette(object sender, RoutedEventArgs e) => _drawer?.Step(-1);
    private void NextPalette(object sender, RoutedEventArgs e) => _drawer?.Step(1);

    private void PreviewPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_drawer != null && ThemeScreen.SelectedValue is string key && key != _activePage)
            NavigateTo(key);
    }

    private void ToggleCardPreview(object sender, RoutedEventArgs e)
    {
        if (_drawer == null) return;
        _previewCards = !_previewCards;
        PreviewDrawerTheme(_drawer.Selection, _drawer.Transparency);
    }

    private void ShowPaletteArt(object sender, RoutedEventArgs e)
    {
        if (_drawer == null) return;
        OriginalThemeImage.Source = _drawer.Selection.IsMoon
            ? MoonArt.Get("moon")
            : DesktopThemeArt.Still(_drawer.Selection.Id);
        if (OriginalThemeImage.Source != null) OriginalArtwork.Visibility = Visibility.Visible;
    }

    private void HidePaletteArt()
    {
        OriginalArtwork.Visibility = Visibility.Collapsed;
        OriginalThemeImage.Source = null;
    }
    private void DismissPaletteArt(object sender, RoutedEventArgs e) => HidePaletteArt();
    private void ClosePaletteArt(object sender, MouseButtonEventArgs e) => HidePaletteArt();

    private void ShowPreviewToolbar()
    {
        if (_drawer == null) return;
        SelectedThemeName.Text = _drawer.Selection.Name;
        ViewThemeArt.IsEnabled = _drawer.Selection.IsMoon || !_drawer.Selection.IsPlain;
        PreviewCards.Opacity = _previewCards ? 1 : .62;
        PreviewCards.Content = _previewCards ? "主题卡片" : "简洁卡片";
        PreviewCards.IsEnabled = _drawer.Selection.IsMoon || (!App.Config.Settings.DesktopLightweight && !_drawer.Selection.IsPlain);
        PreviewCards.Visibility = _drawer.Selection.IsDefault ? Visibility.Collapsed : Visibility.Visible;
        ThemeScreen.SelectedValue = _activePage;
        PreviewTools.Visibility = Visibility.Visible;
        WorkbenchBrand.Visibility = AppearanceTools.Visibility = Visibility.Collapsed;
    }

    private void ToggleThemeDrawer()
    {
        if (_drawer != null) { CloseThemeDrawer(false); return; }
        if (IsRdpViewportVisible || _chromeFullscreen) return;
        var drawer = new ThemeDrawer();
        _drawer = drawer;
        _priorShellMargin = Shell.Margin;
        ThemeDrawerHost.Children.Add(drawer);
        ThemeDrawerHost.Visibility = Visibility.Visible;
        drawer.Preview += PreviewDrawerTheme;
        drawer.CloseRequested += CloseThemeDrawer;
        SizeChanged += ThemeDrawer_Resize;
        PreviewKeyDown += ThemeDrawer_PreviewKeyDown;
        _previewCards = App.Config.Settings.DesktopThemeCards;
        RootLayer.SizeChanged += ThemeDrawer_Resize;
        LayoutDrawer();
        drawer.Reset();
        ShowPreviewToolbar();
        drawer.Dismiss.Focus();
    }

    private void LayoutDrawer()
    {
        if (_drawer == null) return;
        double available = RootLayer.ActualWidth > 0 ? RootLayer.ActualWidth : ActualWidth;
        double width = available < 1250 ? 206 : 222;
        ViewThemeArt.Visibility = available < 1190 ? Visibility.Collapsed : Visibility.Visible;
        _drawer.Width = width;
        var margin = _priorShellMargin;
        if (available - width >= 940) margin.Right += width;
        Shell.Margin = margin;
    }

    private void ThemeDrawer_Resize(object sender, SizeChangedEventArgs e) => LayoutDrawer();

    private void ThemeDrawer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (OriginalArtwork.Visibility == Visibility.Visible) HidePaletteArt();
        else CloseThemeDrawer(false);
    }

    private void RefreshThemeDrawer()
    {
        if (!_previewingTheme && _drawer != null) { _previewCards = App.Config.Settings.DesktopThemeCards; _drawer.Reset(); ShowPreviewToolbar(); }
    }

    private void PreviewDrawerTheme(DesktopPalette? palette, int transparency)
    {
        if (_drawer == null) return;
        _previewingTheme = true;
        try
        {
            if (palette != null) ThemeManager.PreviewPalette(palette, _previewCards);
            ShowPreviewToolbar();
            RefreshSceneBanner();
            _mainPageCards.PreviewTransparency(App.Config.Settings.DesktopLightweight ? 0 : transparency);
        }
        finally { _previewingTheme = false; }
    }

    private void CloseThemeDrawer(bool commit)
    {
        var drawer = _drawer;
        if (drawer == null) return;
        _drawer = null;
        RootLayer.SizeChanged -= ThemeDrawer_Resize;
        HidePaletteArt();
        PreviewTools.Visibility = Visibility.Collapsed;
        WorkbenchBrand.Visibility = AppearanceTools.Visibility = IsRdpViewportVisible ? Visibility.Collapsed : Visibility.Visible;
        PreviewKeyDown -= ThemeDrawer_PreviewKeyDown;
        SizeChanged -= ThemeDrawer_Resize;
        drawer.Preview -= PreviewDrawerTheme;
        drawer.CloseRequested -= CloseThemeDrawer;
        ThemeDrawerHost.Visibility = Visibility.Collapsed;
        ThemeDrawerHost.Children.Clear();
        Shell.Margin = _priorShellMargin;
        if (commit)
        {
            var settings = App.Config.Settings;
            var choice = drawer.Selection;
            var current = drawer.Original;
            if (current.Id != choice.Id)
            {
                if (choice.Dark) settings.DarkThemeId = choice.Id;
                else settings.LightThemeId = choice.Id;
                if (choice.Partner is { } partner)
                {
                    if (partner.Dark) settings.DarkThemeId = partner.Id;
                    else settings.LightThemeId = partner.Id;
                }
                if (current.Dark != choice.Dark) settings.ThemeMode = choice.Dark ? 2 : 1;
            }
            if (!settings.DesktopLightweight) settings.CardTransparency = drawer.Transparency;
            settings.DesktopThemeCards = _previewCards;
            ConfigStore.Save(App.Config);
        }
        ThemeManager.Apply();
        RefreshSceneBanner();
        if (ThemeShortcut.IsVisible && !IsRdpViewportVisible) ThemeShortcut.Focus();
    }
}
