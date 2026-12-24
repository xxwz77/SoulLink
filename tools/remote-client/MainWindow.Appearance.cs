using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.Views;

namespace SoulLink.RemoteClient;

public partial class MainWindow
{
    private StandaloneMoonStage? _stage;
    private readonly Grid _frame = StandaloneMoonStage.GoldFrame();
    private static readonly (string Key, string Light, string Dark)[] MoonPalette =
    [
        ("Ink", "#30243F", "#F7F1FF"), ("Muted", "#604F77", "#D9CCE8"),
        ("Surface", "#FCFFFCFF", "#FA242139"), ("PopupSurface", "#FFF9FF", "#29243F"),
        ("Field", "#F7F3FC", "#302B49"), ("Border", "#AF99CB", "#827196"),
        ("Accent", "#7442B1", "#E6C8FF"), ("Selected", "#E4D6F9", "#57416F"),
        ("Highlight", "#EFDBF3", "#644F80"), ("Hover", "#ECE1FA", "#4F426B"),
        ("Pressed", "#E1CFF6", "#644D81"), ("Disabled", "#EDE9F4", "#2B263B"),
        ("DisabledInk", "#766780", "#B7AFC7")
    ];

    private static ImageSource MoonImage(string name)
    {
        var image = new BitmapImage(new Uri($"pack://application:,,,/Assets/Moon/{name}.png"));
        image.Freeze();
        return image;
    }

    private void InitializeAppearance()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        _stage = new StandaloneMoonStage(this, true, version, MoonImage);
        Waiting.Children.Add(_stage);
        Grid.SetRowSpan(_frame, 2);
        PanelLayers.Children.Insert(0, _frame);
        Appearance.SelectedIndex = _settings.Theme switch { "moon-light" => 1, "moon-dark" => 2, _ => 0 };
        Lightweight.IsChecked = _settings.Lightweight;
        ApplyAppearance();
        Appearance.SelectionChanged += (_, _) =>
        {
            if (Appearance.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            _settings.Theme = id;
            ApplyAppearance();
            _settings.Save();
        };
        Lightweight.Click += (_, _) =>
        {
            _settings.Lightweight = Lightweight.IsChecked == true;
            ApplyAppearance();
            _settings.Save();
        };
        StatusBadge.SizeChanged += (_, _) => PositionConnectionOverlay();
    }

    private void ApplyAppearance()
    {
        bool moon = _settings.Theme is "moon-light" or "moon-dark";
        bool dark = _settings.Theme == "moon-dark";
        foreach (var (key, light, night) in MoonPalette)
        {
            if (!moon)
            {
                Resources.Remove(key);
                continue;
            }
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            Resources[key] = brush;
        }
        _stage!.SetAppearance(moon, dark, _settings.Lightweight);
        _frame.Visibility = Seal.Visibility = Brand.Visibility = moon ? Visibility.Visible : Visibility.Collapsed;
        Seal.Source = moon ? MoonImage("compass") : null;
        Brand.Source = moon ? MoonImage("knot") : null;
        DestinationRow.Columns = moon ? 2 : 1;
        DeviceField.Margin = moon ? new Thickness(0, 0, 5, 0) : new Thickness();
        SessionField.Margin = moon ? new Thickness(5, 0, 0, 0) : new Thickness();
        MenuPanel.Width = moon ? 390 : 322;
        MenuPanel.CornerRadius = new CornerRadius(moon ? 23 : 12);
        MenuPanel.Padding = new Thickness(moon ? 5 : 0);
        FieldScroll.Margin = moon ? new Thickness(12, 20, 16, 0) : new Thickness();
        ConnectionFields.Margin = moon ? new Thickness(9, 0, 9, 2) : new Thickness(16, 14, 16, 4);
        Actions.Margin = moon ? new Thickness(21, 10, 21, 20) : new Thickness(16, 8, 16, 14);
        if (moon)
        {
            MenuPanel.BorderBrush = new SolidColorBrush(Color.FromRgb(204, 161, 109));
            Connect.Tag = "MoonPrimary";
            foreach (var field in new Control[] { Address, Username, Password })
                field.SetResourceReference(TemplateProperty, "MoonField");
            FieldScroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = FindResource("MoonScroll");
        }
        else
        {
            MenuPanel.SetResourceReference(Border.BorderBrushProperty, "Border");
            Connect.ClearValue(TagProperty);
            foreach (var field in new Control[] { Address, Username, Password })
                field.ClearValue(TemplateProperty);
            FieldScroll.Resources.Remove(typeof(System.Windows.Controls.Primitives.ScrollBar));
            StatusBadge.Margin = new Thickness(12, 12, 260, 0);
        }
        PositionConnectionOverlay();
    }

    private void ArrangeMoonStage(Canvas area, Point toolbarPosition)
    {
        if (_stage?.Visibility != Visibility.Visible) return;
        // The user can drag the menu anywhere. Place the portrait and status on the wider free side.
        bool open = MenuPanel.Visibility == Visibility.Visible;
        double start = open ? Canvas.GetLeft(MenuPanel) : toolbarPosition.X;
        double end = start + (open ? MenuPanel.Width : ConnectionToolbar.ActualWidth);
        double left = start >= area.ActualWidth - end ? 0 : end;
        double right = left == 0 ? area.ActualWidth - start : 0;
        StatusBadge.Margin = new Thickness(left + OverlayInset, OverlayInset, right + OverlayInset, 0);
        _stage.SetSlot(left, StatusBadge.ActualHeight + OverlayInset, right);
    }
}
