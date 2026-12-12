using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private void InitializeAccountColumns(double[]? saved)
    {
        var columns = AccountColumns.ColumnDefinitions;
        _defaultColumnWeights = columns.Cast<ColumnDefinition>().Select(c => c.Width.Value).ToArray();
        var headings = AccountColumns.Children.OfType<TextBlock>().ToArray();
        bool restore = saved != null && saved.Length == columns.Count &&
            saved.All(value => double.IsFinite(value) && value > 0 && value <= 1);
        for (int i = 0; i < columns.Count; i++)
        {
            columns[i].MinWidth = 38;
            if (restore) columns[i].Width = new GridLength(saved![i], GridUnitType.Star);
            if (i == columns.Count - 1) break;
            var grip = new GridSplitter
            {
                Style = (Style)FindResource("AccountColumnGrip"),
                ToolTip = "拖动调整列宽，双击恢复默认"
            };
            AutomationProperties.SetName(grip, "调整列宽 · " + headings[i].Text);
            Grid.SetColumn(grip, i);
            grip.DragCompleted += (_, e) => { if (!e.Canceled) SaveAccountColumns(); };
            grip.KeyUp += (_, e) => { if (e.Key is Key.Left or Key.Right) SaveAccountColumns(); };
            grip.MouseDoubleClick += (_, e) =>
            {
                e.Handled = true;
                foreach (ColumnDefinition column in columns)
                    column.Width = new GridLength(_defaultColumnWeights[columns.IndexOf(column)], GridUnitType.Star);
                SaveAccountColumns();
            };
            AccountColumns.Children.Add(grip);
        }
    }

    private double[] _defaultColumnWeights = [];

    private void BindAccountColumns(object sender, RoutedEventArgs e)
    {
        var row = (Grid)sender;
        for (int i = 0; i < row.ColumnDefinitions.Count; i++)
        {
            var cell = row.ColumnDefinitions[i];
            if (BindingOperations.IsDataBound(cell, ColumnDefinition.WidthProperty)) continue;
            cell.MinWidth = AccountColumns.ColumnDefinitions[i].MinWidth;
            BindingOperations.SetBinding(cell, ColumnDefinition.WidthProperty,
                new Binding(nameof(ColumnDefinition.Width)) { Source = AccountColumns.ColumnDefinitions[i], Mode = BindingMode.OneWay });
        }
    }

    private void AccountViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer scroll && e.ViewportWidth > 0 &&
            scroll.TemplatedParent == AccountsList && e.ViewportWidthChange != 0)
            AccountColumns.Margin = new Thickness(0, 0, Math.Max(0, AccountsList.ActualWidth - e.ViewportWidth), 0);
    }

    private void SaveAccountColumns()
    {
        double[] weights = AccountColumns.ColumnDefinitions.Cast<ColumnDefinition>().Select(c => c.Width.Value).ToArray();
        double sum = weights.Sum();
        if (sum <= 0 || !double.IsFinite(sum) || weights.Any(w => w <= 0)) return;
        var state = ConfigStore.LoadState();
        state.OverviewAccountColumnWeights = weights.Select(w => w / sum).ToArray();
        ConfigStore.SaveState(state);
    }
}
