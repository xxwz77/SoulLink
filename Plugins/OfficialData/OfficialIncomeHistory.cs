using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Services;

namespace SoulLink.Plugins.OfficialData;

internal sealed class OfficialIncomeHistory : StackPanel
{
    private readonly ComboBox _year = new() { MinWidth = 95, Margin = new Thickness(10, 0, 6, 0) };
    private readonly Button _zoom = new() { Content = "放大图表" };
    private readonly TextBlock _detail = Label("", "TextPrimary");
    private readonly StackPanel _plot = new();
    private IReadOnlyList<(DateOnly Month, MiyousheMonthlyIncome Income)> _months = [];
    private MonthlyIncomeChart? _chart;
    private int? _selectedYear;
    private bool _expanded;

    internal OfficialIncomeHistory()
    {
        var header = new WrapPanel();
        var title = Label("旅行札记月度历史", "TextPrimary");
        title.FontSize = 16;
        title.FontWeight = FontWeights.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        header.Children.Add(_year);
        header.Children.Add(_zoom);
        Children.Add(header);
        Children.Add(_detail);
        Children.Add(_plot);

        AutomationProperties.SetName(_year, "月度历史年份");
        AutomationProperties.SetLiveSetting(_detail, AutomationLiveSetting.Polite);
        _year.SelectionChanged += (_, _) => RenderYear();
        _zoom.SetResourceReference(StyleProperty, "GhostButton");
        _zoom.Click += (_, _) => SetExpanded(!_expanded);
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || !_expanded) return;
            SetExpanded(false);
            _zoom.Focus();
            args.Handled = true;
        };
        ShowStatus("暂无月度札记记录。");
    }

    internal void ShowStatus(string message)
    {
        _months = [];
        _year.Visibility = _zoom.Visibility = Visibility.Collapsed;
        _year.ItemsSource = null;
        _plot.Children.Clear();
        _chart = null;
        _detail.Text = message;
    }

    internal void SetHistory(IEnumerable<MiyousheMonthlyIncome> history)
    {
        _months = history.Select(record => (Month: ParseMonth(record.Month), Income: record))
            .Where(record => record.Month.HasValue && (record.Income.Primogems is >= 0 || record.Income.Mora is >= 0))
            .Select(record => (record.Month!.Value, record.Income)).ToArray();
        var years = _months.Select(month => month.Month.Year).Distinct().OrderDescending().ToArray();
        if (years.Length == 0)
        {
            ShowStatus("此角色暂无月度札记记录。");
            return;
        }
        _year.ItemsSource = years;
        _year.Visibility = _zoom.Visibility = Visibility.Visible;
        _year.SelectedItem = _selectedYear.HasValue && years.Contains(_selectedYear.Value) ? _selectedYear.Value : years[0];
    }

    private void RenderYear()
    {
        if (_year.SelectedItem is not int year) return;
        _selectedYear = year;
        var chart = new MonthlyIncomeChart(year, _months.Where(month => month.Month.Year == year)
            .Select(month => (month.Month.Month, month.Income)));
        chart.MonthChanged += () => _detail.Text = chart.Detail;
        _plot.Children.Clear();
        var legend = new WrapPanel { Margin = new Thickness(0, 6, 0, 1) };
        legend.Children.Add(Label("● 原石 · 左轴", "DesktopAccent", new Thickness(0, 0, 15, 0)));
        legend.Children.Add(Label("◆ 摩拉 · 右轴", "VioletBrush"));
        _plot.Children.Add(legend);
        _plot.Children.Add(chart);
        _chart = chart;
        _detail.Text = chart.Detail;
        SetExpanded(_expanded);
    }

    internal void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        _zoom.Content = expanded ? "收起图表" : "放大图表";
        if (_chart != null) _chart.Height = expanded ? 435 : 230;
    }

    private static DateOnly? ParseMonth(string month) =>
        DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    internal static TextBlock Label(string text, string brush, Thickness? margin = null)
    {
        var label = new TextBlock { Text = text, Margin = margin ?? new Thickness(0, 4, 0, 4), TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return label;
    }
}

internal sealed class MonthlyIncomeChart : Control
{
    private const int Ticks = 4;
    private readonly int _year;
    private readonly MiyousheMonthlyIncome?[] _months = new MiyousheMonthlyIncome?[12];
    private readonly double _gemsStep;
    private readonly double _moraStep;
    private int _selected;

    private static readonly DependencyProperty GemsBrush = ChartBrush("GemsBrush", Brushes.DeepSkyBlue);
    private static readonly DependencyProperty MoraBrush = ChartBrush("MoraBrush", Brushes.MediumPurple);
    private static readonly DependencyProperty LinesBrush = ChartBrush("LinesBrush", Brushes.DimGray);
    private static readonly DependencyProperty LabelBrush = ChartBrush("LabelBrush", Brushes.WhiteSmoke);
    private static DependencyProperty ChartBrush(string name, Brush fallback) => DependencyProperty.Register(name,
        typeof(Brush), typeof(MonthlyIncomeChart), new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    internal MonthlyIncomeChart(int year, IEnumerable<(int Month, MiyousheMonthlyIncome Income)> months)
    {
        _year = year;
        foreach (var (month, income) in months) _months[month - 1] = income;
        _selected = Math.Max(0, Array.FindLastIndex(_months, income => income != null));
        _gemsStep = AxisStep(income => income.Primogems);
        _moraStep = AxisStep(income => income.Mora);
        SetResourceReference(GemsBrush, "DesktopAccent");
        SetResourceReference(MoraBrush, "VioletBrush");
        SetResourceReference(LinesBrush, "StrokeMid");
        SetResourceReference(LabelBrush, "TextSecondary");
        Focusable = true;
        IsTabStop = true;
        AutomationProperties.SetName(this, $"{_year} 年原石与摩拉月度收益");
        AutomationProperties.SetHelpText(this, "使用左右方向键查看月份，Home 和 End 跳转到一月和十二月。");
    }

    internal event Action? MonthChanged;
    internal string Detail => $"{_year} 年 {_selected + 1} 月 · 原石 {Amount(_months[_selected]?.Primogems)} · 摩拉 {Amount(_months[_selected]?.Mora)}";

    private Rect Plot
    {
        get
        {
            double inset = Math.Min(52, ActualWidth * 0.17);
            return new Rect(inset, 14, Math.Max(0, ActualWidth - inset * 2), Math.Max(0, ActualHeight - 42));
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        Rect plot = Plot;
        if (plot.Width <= 0 || plot.Height <= 0) return;
        Brush gems = (Brush)GetValue(GemsBrush), mora = (Brush)GetValue(MoraBrush), labels = (Brush)GetValue(LabelBrush);
        var grid = new Pen((Brush)GetValue(LinesBrush), 1);
        for (int tick = 0; tick <= Ticks; tick++)
        {
            double y = plot.Bottom - tick * plot.Height / Ticks;
            dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            DrawText(dc, AxisLabel(tick * _gemsStep), gems, plot.Left - 6, y, TextAlignment.Right);
            DrawText(dc, AxisLabel(tick * _moraStep), mora, plot.Right + 6, y, TextAlignment.Left);
        }
        for (int i = 0; i < 12; i++)
            if (plot.Width >= 290 || i % 2 == 0)
                DrawText(dc, $"{i + 1}月", labels, AtX(plot, i), plot.Bottom + 17, TextAlignment.Center);

        double cursor = AtX(plot, _selected);
        dc.DrawLine(new Pen(labels, 1) { DashStyle = DashStyles.Dash }, new Point(cursor, plot.Top), new Point(cursor, plot.Bottom));
        DrawSeries(dc, plot, gems, _gemsStep, income => income.Primogems, diamonds: false);
        DrawSeries(dc, plot, mora, _moraStep, income => income.Mora, diamonds: true);
    }

    private void DrawSeries(DrawingContext dc, Rect plot, Brush color, double step,
        Func<MiyousheMonthlyIncome, long?> project, bool diamonds)
    {
        var pen = new Pen(color, 2);
        Point? previous = null;
        for (int index = 0; index < _months.Length; index++)
        {
            if (_months[index] is not { } month || project(month) is not long amount || amount < 0)
            {
                previous = null;
                continue;
            }
            var point = new Point(AtX(plot, index), plot.Bottom - plot.Height * amount / (Ticks * step));
            if (previous is Point last) dc.DrawLine(pen, last, point);
            double radius = index == _selected ? 5 : 3.5;
            if (diamonds)
            {
                var marker = new StreamGeometry();
                using (var path = marker.Open())
                {
                    path.BeginFigure(new Point(point.X, point.Y - radius), isFilled: true, isClosed: true);
                    path.LineTo(new Point(point.X + radius, point.Y), true, false);
                    path.LineTo(new Point(point.X, point.Y + radius), true, false);
                    path.LineTo(new Point(point.X - radius, point.Y), true, false);
                }
                dc.DrawGeometry(color, null, marker);
            }
            else dc.DrawEllipse(color, null, point, radius, radius);
            previous = point;
        }
    }

    private void DrawText(DrawingContext dc, string value, Brush color, double x, double y, TextAlignment alignment)
    {
        var formatted = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), 11, color, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (alignment == TextAlignment.Center) x -= formatted.Width / 2;
        if (alignment == TextAlignment.Right) x -= formatted.Width;
        dc.DrawText(formatted, new Point(x, y - formatted.Height / 2));
    }

    private double AxisStep(Func<MiyousheMonthlyIncome, long?> project)
    {
        double ideal = Math.Max(1, _months.Max(row => row == null ? 0 : project(row) ?? 0) / (double)Ticks);
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(ideal)));
        return Math.Ceiling(new[] { 1d, 2d, 2.5, 5d, 10d }.FirstOrDefault(step => step >= ideal / magnitude, 10d) * magnitude);
    }

    private static string AxisLabel(double amount) => amount switch
    {
        >= 100_000_000 => (amount / 100_000_000).ToString("0.##") + "亿",
        >= 10_000 => (amount / 10_000).ToString("0.##") + "万",
        _ => amount.ToString("0.##")
    };

    private static string Amount(long? value) => value is >= 0 ? value.Value.ToString("N0") : "暂无数据";
    private static double AtX(Rect plot, int month) => plot.Left + month * plot.Width / 11;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Inspect(e.GetPosition(this).X);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        Inspect(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        Inspect(e.GetTouchPoint(this).Position.X);
        e.Handled = true;
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        Inspect(e.GetTouchPoint(this).Position.X);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int next = e.Key switch { Key.Left => _selected - 1, Key.Right => _selected + 1, Key.Home => 0, Key.End => 11, _ => -1 };
        if (e.Key is not (Key.Left or Key.Right or Key.Home or Key.End)) return;
        SelectMonth(next);
        e.Handled = true;
    }

    internal void Inspect(double x)
    {
        Rect plot = Plot;
        if (plot.Width > 0) SelectMonth((int)Math.Round((x - plot.Left) / plot.Width * 11));
    }

    private void SelectMonth(int ordinal)
    {
        int month = Math.Clamp(ordinal, 0, 11);
        if (month == _selected) return;
        _selected = month;
        InvalidateVisual();
        MonthChanged?.Invoke();
    }
}
