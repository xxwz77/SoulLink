using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace SoulLink.Services;

internal sealed class NativeConnectionBar : Border
{
    private static readonly Thickness StatusPadding = new(6, 1, 6, 1);
    private static readonly Thickness StatusMargin = new(0, 0, 4, 0);
    private readonly TextBlock _details = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 8, 0)
    };
    private readonly TextBlock _input = new();
    private readonly Ellipse _inputDot = new();
    private readonly Border _pointer;
    private readonly TextBlock _pointerText = new();
    private readonly Ellipse _pointerDot = new();
    private const double LabelSize = 12, ItemHeight = 24;
    private readonly Grid _row = new();
    internal ScrollViewer Commands { get; } = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        PanningMode = PanningMode.HorizontalOnly,
        Focusable = false
    };
    internal Button ModeButton { get; } = CommandButton();
    internal Button ScaleButton { get; } = CommandButton();
    internal Button MaskButton { get; } = CommandButton();
    internal Button TakeoverButton { get; } = new()
    {
        Padding = StatusPadding,
        Margin = StatusMargin,
        VerticalAlignment = VerticalAlignment.Center
    };
    private (bool ReadOnly, NativeManualCondition Input, bool CanWake, bool FreeLook)? _lastState;
    internal bool TakeoverRequestsRelease => _lastState?.Input is NativeManualCondition.Taken or NativeManualCondition.Unlocking;

    internal NativeConnectionBar()
    {
        Visibility = Visibility.Collapsed;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Padding = new Thickness(5, 2, 1, 2);
        Height = ItemHeight + 6;
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "DialogSurface");
        SetResourceReference(BorderBrushProperty, "StrokeSoft");
        _details.SetResourceReference(StyleProperty, "BaseText");

        _details.FontSize = LabelSize;
        _details.MaxWidth = 165;
        _details.HorizontalAlignment = HorizontalAlignment.Left;
        _pointerDot.SetResourceReference(Shape.FillProperty, "TextSecondary");
        _pointer = new Border
        {
            Child = StateLabel(_pointerDot, _pointerText),
            Height = ItemHeight,
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            Padding = StatusPadding,
            Margin = StatusMargin,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        _pointer.SetResourceReference(BorderBrushProperty, "StrokeSoft");
        _pointer.SetResourceReference(BackgroundProperty, "HoverFill");
        TakeoverButton.SetResourceReference(StyleProperty, "PillButton");
        TakeoverButton.SetResourceReference(Control.BorderBrushProperty, "StrokeSoft");
        TakeoverButton.SetResourceReference(Control.BackgroundProperty, "HoverFill");
        TakeoverButton.Content = StateLabel(_inputDot, _input);

        TakeoverButton.Height = ItemHeight;
        TakeoverButton.FontSize = LabelSize;
        ModeButton.Content = new TextBlock { TextWrapping = TextWrapping.NoWrap, FontSize = LabelSize };
        foreach (var item in new FrameworkElement[] { _details, ModeButton, ScaleButton, MaskButton, _pointer, TakeoverButton })
        {
            Grid.SetColumn(item, _row.ColumnDefinitions.Count);
            _row.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = item == _details ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
                MinWidth = item == _details ? 36 : 0
            });
            _row.Children.Add(item);
            if (item != _details)
            {
                item.SizeChanged += (_, _) => UpdateRowMinimum();
                item.IsVisibleChanged += (_, _) => UpdateRowMinimum();
            }
        }
        // Give the model name the remaining width. Even a very narrow tile keeps one line.
        Commands.SizeChanged += (_, e) => _row.Width = e.NewSize.Width;
        Commands.Content = _row;
        Commands.PreviewMouseWheel += (_, e) =>
        {
            if (Commands.ScrollableWidth <= 0) return;
            Commands.ScrollToHorizontalOffset(Commands.HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        };
        Child = Commands;
    }

    private void UpdateRowMinimum()
    {
        double minimum = _row.ColumnDefinitions[0].MinWidth;
        foreach (FrameworkElement item in _row.Children)
            if (item != _details && item.Visibility == Visibility.Visible)
                minimum += item.ActualWidth + item.Margin.Left + item.Margin.Right;
        if (_row.MinWidth != minimum) _row.MinWidth = minimum;
    }

    internal void AlignToPicture(Rect pictureBounds, double hostWidth)
    {
        if (pictureBounds.IsEmpty || pictureBounds.Width <= 0 || hostWidth <= 0) return;
        var inset = new Thickness(Math.Max(0, pictureBounds.Left), 0,
            Math.Max(0, hostWidth - pictureBounds.Right), 0);
        if (Margin != inset) Margin = inset;
    }

    internal void Update(string details, bool readOnly, NativeManualCondition input, bool canWake, bool freeLook = false)
    {
        if (!Equals(_details.ToolTip, details))
        {
            _details.Text = details.Replace("GPU 画面 · ", "").Replace("Intel(R) ", "Intel ")
                .Replace(" Graphics", "").Replace("NVIDIA GeForce ", "").Replace("CPU · 兼容位图", "CPU 位图");
            _details.ToolTip = details;
        }
        if (_lastState == (readOnly, input, canWake, freeLook)) return;
        _lastState = (readOnly, input, canWake, freeLook);
        _pointerText.Text = freeLook ? "自由视角" : "桌面模式";
        _pointerDot.SetResourceReference(Shape.FillProperty, freeLook ? "DesktopAccent" : "TextSecondary");
        _pointer.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
        var (label, color) = readOnly ? ("只读画面", "TextSecondary") : input switch
        {
            NativeManualCondition.Taken => ("键鼠已接管", "MintBrush"),
            _ when canWake => ("唤醒并接管", "AmberBrush"),
            NativeManualCondition.Locked => ("键鼠未接管", "AmberBrush"),
            NativeManualCondition.Unlocking => ("正在接管", "AmberBrush"),
            _ => ("键鼠未就绪", "TextSecondary")
        };
        _input.Text = label;
        _inputDot.Visibility = input == NativeManualCondition.Locked && !canWake && !readOnly
            ? Visibility.Collapsed : Visibility.Visible;
        _inputDot.SetResourceReference(Shape.FillProperty, color);
        TakeoverButton.IsEnabled = !readOnly && (canWake || input != NativeManualCondition.Unavailable);
        string help = readOnly ? label : canWake ? "点击一次唤醒画面，就绪后自动接管此会话的键鼠。" : input switch
        {
            NativeManualCondition.Taken => "释放此会话的键鼠。",
            NativeManualCondition.Locked => "接管此会话的键鼠。",
            NativeManualCondition.Unlocking => "取消此会话的键鼠接管。",
            _ => label
        };
        TakeoverButton.ToolTip = help;
        System.Windows.Automation.AutomationProperties.SetName(TakeoverButton, label);
        System.Windows.Automation.AutomationProperties.SetHelpText(TakeoverButton, help);
    }

    private static Button CommandButton()
    {
        var button = new Button
        {
            Visibility = Visibility.Collapsed,
            Height = ItemHeight, FontSize = LabelSize,
            Padding = StatusPadding, Margin = StatusMargin
        };
        button.SetResourceReference(StyleProperty, "GhostButton");
        return button;
    }

    private static StackPanel StateLabel(Ellipse dot, TextBlock label)
    {
        dot.Width = dot.Height = 7;
        dot.Margin = new Thickness(0, 0, 6, 0);
        dot.VerticalAlignment = VerticalAlignment.Center;
        label.SetResourceReference(StyleProperty, "BaseText");
        label.FontSize = LabelSize;
        label.VerticalAlignment = VerticalAlignment.Center;
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal
        };
        panel.Children.Add(dot);
        panel.Children.Add(label);
        return panel;
    }
}
