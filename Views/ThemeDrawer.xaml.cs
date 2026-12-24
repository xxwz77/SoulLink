using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Views;

public partial class ThemeDrawer : UserControl
{
    private readonly Dictionary<string, RadioButton> _tiles = new(StringComparer.Ordinal);
    private DesktopPalette _saved = ThemeManager.Palette;
    private DesktopPalette _selected = ThemeManager.Palette;
    private bool _sync;
    internal event Action<DesktopPalette?, int>? Preview;
    internal event Action<bool>? CloseRequested;

    internal ThemeDrawer()
    {
        InitializeComponent();
        AddGroup("月栖", DesktopPalette.Featured.Where(p => p.IsMoon));
        AddGroup("全新设计", DesktopPalette.Editions);
        AddGroup("经典插画", DesktopPalette.Featured.Where(p => !p.IsMoon));
        AddGroup("纯色", DesktopPalette.Light.Concat(DesktopPalette.DarkThemes));
        AddGroup("人物", DesktopPalette.Portraits.Where(p => !p.IsPoster));
        AddGroup("海报", DesktopPalette.Portraits.Where(p => p.IsPoster));
        Count.Text = _tiles.Count.ToString();
        Dismiss.Click += (_, _) => CloseRequested?.Invoke(false);
        Commit.Click += (_, _) => CloseRequested?.Invoke(true);
        Revert.Click += (_, _) =>
        {
            _selected = DesktopPalette.Default(_selected.Dark);
            foreach (var tile in _tiles.Values) tile.IsChecked = false;
            Preview?.Invoke(_selected, Transparency);
            ShowComparison();
        };
        Compare.Click += (_, _) =>
        {
            bool show = Comparison.Visibility != Visibility.Visible;
            Comparison.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            Compare.Content = show ? "收起对比" : "画廊与并排对比  ↗";
            ShowComparison();
        };
        CardOpacity.ValueChanged += (_, _) =>
        {
            OpacityText.Text = $"{Math.Round(CardOpacity.Value)}%";
            if (!_sync) Preview?.Invoke(null, Transparency);
        };
    }

    internal void Step(int direction)
    {
        var ordered = _tiles.Values.ToArray();
        int at = Array.FindIndex(ordered, tile => tile.IsChecked == true);
        if (at < 0 && direction < 0) at = 0;
        var next = ordered[(at + direction + ordered.Length) % ordered.Length];
        next.IsChecked = true;
        next.BringIntoView();
    }

    internal int Transparency => 100 - (int)Math.Round(CardOpacity.Value);
    internal DesktopPalette Original => _saved;
    internal DesktopPalette Selection => _selected;

    internal void Reset()
    {
        _sync = true;
        try
        {
            _selected = _saved = ThemeManager.Palette;
            var settings = App.Config.Settings;
            CardOpacity.Value = 100 - settings.CardTransparency;
            OpacityText.Text = $"{Math.Round(CardOpacity.Value)}%";
            CardOpacity.IsEnabled = !settings.DesktopLightweight;
            LiteNotice.Visibility = settings.DesktopLightweight ? Visibility.Visible : Visibility.Collapsed;
            if (_tiles.TryGetValue(_selected.Id, out var selected))
            {
                selected.IsChecked = true;
                if (IsVisible) selected.BringIntoView();
            }
            ShowComparison();
        }
        finally { _sync = false; }
    }

    private static StackPanel Thumbnail(DesktopPalette palette, string caption)
    {
        var panel = new StackPanel();
        var sample = new DesktopArtwork { ThemeId = palette.Id, Region = "Preview", Height = palette.IsPlain && !palette.IsMoon ? 26 : 53 };
        sample.SizeChanged += (_, _) => sample.Clip = new RectangleGeometry(new Rect(sample.RenderSize), 5, 5);
        panel.Children.Add(sample);
        panel.Children.Add(new TextBlock
        {
            Text = caption, TextAlignment = TextAlignment.Center, FontSize = 12,
            Margin = new Thickness(0, 4, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis
        });
        return panel;
    }

    private void ShowComparison()
    {
        Comparison.Children.Clear();
        if (Comparison.Visibility != Visibility.Visible) return;
        foreach (var (palette, label) in new[] { (_saved, "使用中"), (_selected, "预览") })
        {
            var panel = Thumbnail(palette, label);
            panel.Margin = new Thickness(3);
            panel.ToolTip = palette.Name;
            Comparison.Children.Add(panel);
        }
        Catalog.ScrollToTop();
    }

    private void AddGroup(string name, IEnumerable<DesktopPalette> palettes)
    {
        var grid = new UniformGrid { Columns = 2 };
        foreach (var palette in palettes)
        {
            var choice = new RadioButton
            {
                Content = Thumbnail(palette, palette.Name), Tag = palette.Id,
                Style = (Style)FindResource("PreviewTile"), GroupName = "DrawerPalette",
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(1,4,1,4), Padding = new Thickness(3), ToolTip = palette.Name
            };
            AutomationProperties.SetName(choice, palette.Name);
            AutomationProperties.SetAutomationId(choice, "Drawer_" + palette.Id);
            choice.Checked += (_, _) =>
            {
                if (_sync || _selected.Id == palette.Id) return;
                _selected = palette;
                Preview?.Invoke(palette, Transparency);
                ShowComparison();
            };
            grid.Children.Add(choice);
            _tiles.Add(palette.Id, choice);
        }
        Groups.Children.Add(new TextBlock
        {
            Text = name is "全新设计" or "人物" ? $"{name} · {grid.Children.Count} 款" : name, Margin = new Thickness(4, 15, 0, 6),
            FontSize = 12, FontWeight = FontWeights.SemiBold
        });
        Groups.Children.Add(grid);
    }
}
