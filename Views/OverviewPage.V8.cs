using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private AccountRow[] _accountSnapshot = [];
    private bool _compactRows;

    // Ledger values belong to a game role. Two sessions can refer to the same role.
    private sealed record IncomePartLine(string Label, string Amount, double Share, string Note);
    private sealed record IncomePickLine(string Label, string Amount);

    private sealed class IncomeTotals
    {
        private readonly HashSet<(string Account, string Role)> _seen = [];
        private long _mora, _gems, _exp;
        private int _moraCount, _gemCount, _expCount, _sessions;
        private bool _partial;
        private readonly Dictionary<DailyMoraLedger.IncomeKind, long> _parts = new();
        private readonly Dictionary<DailyMoraLedger.IncomeKind, string> _labels = new();
        private long _recorded;
        private int _missing;

        public string Recorded => _parts.Count == 0 ? "—" : $"{_recorded:N0} 摩拉" + (_missing > 0 ? " *" : "");
        public IncomePartLine[] Breakdown => _parts.OrderByDescending(pair => pair.Value).Select(pair =>
        {
            double share = _recorded > 0 ? Math.Clamp(100d * pair.Value / _recorded, 0, 100) : 0;
            string label = _labels.GetValueOrDefault(pair.Key) ?? "未分类";
            return new IncomePartLine(label, pair.Value.ToString("N0"), share, $"{label} · {share:N2}%");
        }).ToArray();

        public void Add((string Account, string Role) key, DailyMoraLedger.Composition? diary, long? exp)
        {
            _sessions++;
            if (exp is { } experience)
            {
                _exp += experience;
                _expCount++;
            }
            if (!_seen.Add(key)) return;
            if (diary is { Entries.Count: > 0 })
            {
                _recorded += diary.RecordedAmount;
                _missing += diary.MissingAmountCount;
                if (_labels.Count == 0)
                    foreach (var part in MoraCompositionPresentation.Breakdown(diary).Parts)
                        _labels[part.Kind] = part.Label;
                foreach (var part in diary.Parts)
                    if (part.RecordCount > 0)
                        _parts[part.Kind] = _parts.GetValueOrDefault(part.Kind) + part.Amount;
            }
            if (diary?.Total is { } total)
            {
                _mora += total.Amount;
                _moraCount++;
                _partial |= total.IsPartial;
            }
            if (diary?.Primogems is { } gems)
            {
                _gems += gems;
                _gemCount++;
            }
        }

        private static string Format(long amount, int count, int expected, bool partial = false) =>
            count == 0 ? "—" : amount.ToString("N0") + (partial || count < expected ? " *" : "");

        public string Mora => Format(_mora, _moraCount, _seen.Count, _partial);
        public string Gems => Format(_gems, _gemCount, _seen.Count);
        public string Exp => Format(_exp, _expCount, _sessions);
    }

    private void RefreshMetricValues(AccountRow[] rows, IncomeTotals? income)
    {
        bool today = _followToday || OverviewDay.SelectedDate == DateTime.Today;
        if (income != null)
        {
            var focus = rows.FirstOrDefault(row => row.Id == _selectedAccountId);
            IncomeDetailTitle.Text = $"{focus?.Summary.AccountLabel ?? "全部账号"} · 收益明细";
            var parts = income.Breakdown;
            ShowRows(IncomeParts, parts);
            IncomeSource.Text = parts.Length > 0 ? "札记流水已读取" : "暂无札记流水";
            IncomeRecordedTotal.Text = income.Recorded;
            IncomeMoraEmpty.Visibility = parts.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            MoraValue.Text = income.Mora;
            GemsValue.Text = income.Gems;
            ExpValue.Text = income.Exp;
            PicksLabel.Text = today ? "今日拾取" : "当日拾取";
            return;
        }
        OnlineValue.Text = rows.Count(row => row.Summary.Online).ToString();
        FilterIssues.Content = $"异常 {rows.Count(row => row.Summary.NeedsAttention)}";
        RunningValue.Text = rows.Count(row => row.Summary.Executing).ToString();
        IssuesValue.Text = rows.Count(row => row.Summary.NeedsAttention).ToString();
        FinishedLabel.Text = today ? "今日已完成" : "当日已完成";
    }

    private bool HasAccountFilter() => IncomeMode.IsChecked == true
        ? IncomeRecorded.IsChecked == true : FilterAll.IsChecked != true;

    private bool MatchesAccountFilter(AccountRow row)
    {
        if (IncomeMode.IsChecked == true) return IncomeRecorded.IsChecked != true || row.Summary.HasIncome;
        if (FilterOnline.IsChecked == true) return row.Summary.Online;
        if (FilterRunning.IsChecked == true) return row.Summary.Executing;
        if (FilterIssues.IsChecked == true) return row.Summary.NeedsAttention;
        return true;
    }

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        CloseMoraComposition(restoreFocus: false);
        RefreshOverview();
    }

    private void Metric_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.Tag is "History")
        {
            if (_logHidden) HideLog_Click(sender, e);
            HistoryList.BringIntoView();
            HistoryList.Focus();
            return;
        }
        var filter = button.Tag switch
        {
            "Online" => FilterOnline,
            "Running" => FilterRunning,
            "Issues" => FilterIssues,
            _ => FilterAll
        };
        if (filter.IsChecked == true) FilterAll.IsChecked = true;
        else filter.IsChecked = true;
    }

    private void Density_Click(object sender, RoutedEventArgs e)
    {
        _compactRows = !_compactRows;
        AccountsList.Resources["AccountLineHeight"] = _compactRows ? 36d : 53d;
        DensityButton.ToolTip = _compactRows ? "宽松行距" : "紧凑行距";
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var details = button == ActionsToggle ? ActionsDetails : FlowsDetails;
        bool open = details.Visibility != Visibility.Visible;
        details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        button.Content = open ? "收起" : button == ActionsToggle ? "快捷动作" : "展开";
        if (open) details.BringIntoView();
    }

    private void ScopeSummary_Click(object sender, RoutedEventArgs e)
    {
        if (!HasAccountFilter() || _selectedAccountId != null)
        {
            Rollup_Click(sender, e);
            return;
        }
        if (AccountsList.ItemsSource is not AccountRow[] rows || rows.Length == 0) return;
        SetOverviewScope((rows.FirstOrDefault(row => row.Id == _lastOverviewAccountId) ?? rows[0]).Id);
    }

    private void RefreshFlowSummary()
    {
        if (FlowsList.ItemsSource is not FlowRow[] rows || rows.Length == 0)
        {
            FlowSummary.Text = "暂无流程";
            return;
        }
        var active = rows.FirstOrDefault(row => row.ManualRunPending || row.Status.BrushKey == "RoseBrush");
        FlowSummary.Text = string.Join("      ", rows.OrderByDescending(row => row == active)
            .ThenByDescending(row => row.Flow is { Enabled: true, Paused: false }).Take(2)
            .Select(row => $"{row.OwnerTag} · {row.Name}   {row.ShortStatus}"));
    }

    private void OpenAnalysis_Click(object sender, RoutedEventArgs e) => Host?.NavigateTo("analysis");

    private void OpenRunLog_Click(object sender, RoutedEventArgs e)
    {
        if (Host is not { } host) return;
        var accountId = _selectedAccountId;
        var day = OverviewDay.SelectedDate ?? DateTime.Today;
        host.RunLogView.SetScope(accountId, day);
        host.NavigateTo("runlog");
    }
}
