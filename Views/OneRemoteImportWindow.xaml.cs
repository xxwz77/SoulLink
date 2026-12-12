using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

internal partial class OneRemoteImportWindow : Window
{
    private readonly List<(CheckBox Choice, Account Account)> _available = new();
    private bool _selecting;
    private readonly int _total;

    internal OneRemoteImportWindow(IReadOnlyList<OneRemoteImport.Row> rows)
    {
        InitializeComponent();
        Dialogs.ClipRoundedFrame(Frame);
        MaxHeight = SystemParameters.WorkArea.Height * 0.92;
        MaxWidth = SystemParameters.WorkArea.Width * 0.96;
        _total = rows.Count;
        foreach (var row in rows)
        {
            var lines = new StackPanel();
            void AddLine(string? text, string brush, bool title = false)
            {
                if (string.IsNullOrEmpty(text)) return;
                var line = new TextBlock
                {
                    Text = text, TextWrapping = TextWrapping.Wrap,
                    FontSize = title ? 14 : 12, FontWeight = title ? FontWeights.SemiBold : FontWeights.Normal,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                line.SetResourceReference(TextBlock.ForegroundProperty, brush);
                lines.Children.Add(line);
            }
            AddLine(row.Label, "TextPrimary", true);
            AddLine(row.Detail, "TextSecondary");
            AddLine(row.Error ?? row.Warning, row.Error == null ? "DesktopAccent" : "RoseBrush");
            var check = new CheckBox
            {
                IsChecked = row.Account != null && row.Warning == null,
                IsEnabled = row.Account != null, Content = lines, Margin = new Thickness(2, 6, 8, 6),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            System.Windows.Automation.AutomationProperties.SetName(check, row.Label + " " + row.Detail);
            Choices.Children.Add(check);
            if (row.Account == null) continue;
            _available.Add((check, row.Account));
            check.Checked += SelectionChanged;
            check.Unchecked += SelectionChanged;
        }
        UpdateSelection();
        Loaded += (_, _) => Cancel.Focus();
    }

    internal Account[] Selected => _available.Where(x => x.Choice.IsChecked == true).Select(x => x.Account).ToArray();

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void ToggleAll(object sender, RoutedEventArgs e)
    {
        bool select = _available.Any(x => x.Choice.IsChecked != true);
        _selecting = true;
        try { foreach (var item in _available) item.Choice.IsChecked = select; }
        finally { _selecting = false; }
        UpdateSelection();
    }

    private void SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (!_selecting) UpdateSelection();
    }

    private void UpdateSelection()
    {
        int count = _available.Count(x => x.Choice.IsChecked == true);
        Summary.Text = $"共 {_total} 条  ·  已选 {count} 条  ·  跳过重复或无效项 {_total - _available.Count} 条";
        SelectAll.IsEnabled = _available.Count > 0;
        SelectAll.Content = count > 0 && count == _available.Count ? "取消全选" : "全选";
        Import.IsEnabled = count > 0;
        Import.Content = count > 0 ? $"导入 {count} 个用户" : "导入所选";
    }

    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
