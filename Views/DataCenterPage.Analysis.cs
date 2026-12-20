using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class DataCenterPage
{
    private sealed record AnalysisSource(string Id, string RecordAccount, string Caption);
    private sealed record AnalysisItem(int Rank, string Name, long Count, double Ratio);
    private sealed record AnalysisRoute(string Time, string Name, string Status, int Picks);

    private const double AnalysisSplitWidth = 794;
    private const double AnalysisCompactHeight = 470;
    private const int AnalysisPreviewRows = 7;

    private bool _analysisReady;
    private bool _analysisWideLayout;
    private bool _syncingAnalysis;
    private AnalysisSource[] _analysisSources = [];
    private DateTime _shownAnalysisDay;
    private DesktopRunHistory.Entry[] _analysisRuns = [];
    private bool _analysisLoaded;
    private long _nextAnalysisRead;
    private long _nextAnalysisPicksRead;
    private int _analysisKindCount;
    private string? _openAnalysisRunId;
    private DesktopRunHistory.Entry? _analysisRun;
    private CancellationTokenSource? _analysisRead;
    private CancellationTokenSource? _analysisDetailRead;
    private bool _resumeAnalysisDetail;
    private int _analysisLogLimit;

    private void InitializeAnalysis()
    {
        AnalysisDay.DisplayDateEnd = DateTime.Today;
        AnalysisDay.SelectedDate = DateTime.Today;
        _analysisReady = true;
    }

    private void SyncAnalysisDayFromLog()
    {
        AnalysisDay.DisplayDateEnd = DateTime.Today;
        AnalysisDay.SelectedDate = RunLogView.SelectedDay;
    }

    private void DataTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_analysisReady || e.Source != DataTabs || _pageDisplay == DesktopDisplay.Hidden) return;
        if (RunLogTab.IsSelected)
        {
            var log = RunLogView;
            var day = AnalysisDay.SelectedDate ?? DateTime.Today;
            if (log.SelectedAccountId != _focusedAccountId || log.SelectedDay != day)
                log.SetScope(_focusedAccountId, day);
        }
        else if (e.RemovedItems.Contains(RunLogTab))
        {
            SetFocusedAccount(RunLogView.SelectedAccountId);
            SyncAnalysisDayFromLog();
        }
        else
        {
            CancelCollection();
            CancelAnalysis();
            _dataScopeGeneration++;
        }
        SetDisplay(_pageDisplay, entered: true);
    }

    private void AnalysisDay_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_analysisReady && _refreshTick.Visible && IsVisible && AnalysisTab.IsSelected)
            RefreshAnalysis(force: true);
    }

    private void AnalysisToday_Click(object sender, RoutedEventArgs e)
    {
        AnalysisDay.DisplayDateEnd = DateTime.Today;
        if (AnalysisDay.SelectedDate == DateTime.Today) RefreshAnalysis(force: true);
        else AnalysisDay.SelectedDate = DateTime.Today;
    }

    private void AnalysisFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_analysisReady || _syncingAnalysis) return;
        ApplyAnalysisLayout();
        RenderAnalysisRows();
    }

    private void AnalysisPanels_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_analysisReady || !e.WidthChanged) return;
        bool wide = e.NewSize.Width >= AnalysisSplitWidth;
        if (_analysisWideLayout == wide) return;
        _analysisWideLayout = wide;
        ApplyAnalysisLayout();
    }

    private void ApplyAnalysisLayout()
    {
        AnalysisPanelGapColumn.Width = new GridLength(_analysisWideLayout ? 17 : 0);
        AnalysisPicksColumn.Width = _analysisWideLayout ? new GridLength(.455, GridUnitType.Star) : new GridLength(0);
        AnalysisRunsRow.Height = new GridLength(_analysisWideLayout ? 1 : 1.35, GridUnitType.Star);
        AnalysisRunsRow.MaxHeight = AnalysisAllRows.IsChecked == true ? double.PositiveInfinity : AnalysisCompactHeight;
        AnalysisPanelGapRow.Height = new GridLength(_analysisWideLayout ? 0 : 12);
        AnalysisPicksRow.Height = _analysisWideLayout ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(AnalysisPickPanel, _analysisWideLayout ? 0 : 2);
        Grid.SetColumn(AnalysisPickPanel, _analysisWideLayout ? 2 : 0);
    }

    private Account[] AnalysisAccounts()
    {
        var accounts = AccountScope.Accounts(App.Config);
        return _focusedAccountId == null ? accounts.Where(account => !string.IsNullOrWhiteSpace(account.UserName)).ToArray() :
            FindFocusedAccount(accounts) is { } focused ? [focused] : [];
    }

    private void RefreshAnalysis(bool force = false)
    {
        if (!_analysisReady || !_refreshTick.Visible || !AnalysisTab.IsSelected || !IsVisible) return;
        var accounts = AnalysisAccounts();
        var sources = accounts.Select(account => new AnalysisSource(account.Id, LanAgentLogs.RecordAccountFor(account), account.Caption)).ToArray();
        var today = DateTime.Today;
        if (AnalysisDay.DisplayDateEnd != today) AnalysisDay.DisplayDateEnd = today;
        var day = AnalysisDay.SelectedDate?.Date ?? today;
        bool changed = day != _shownAnalysisDay || !sources.SequenceEqual(_analysisSources);
        if (changed)
        {
            CancelAnalysis();
            _analysisSources = sources;
            _shownAnalysisDay = day;
            _analysisRuns = [];
            _analysisLoaded = false;
            _analysisKindCount = 0;
            AnalysisPicks.ItemsSource = null;
            AnalysisPickKindCount.Text = "—";
            AnalysisEmptyPicks.Visibility = Visibility.Collapsed;
            SetAnalysisRun(null);
            _nextAnalysisPicksRead = 0;
            RenderAnalysisRows();
        }
        AnalysisOpenBrowser.IsEnabled = WebHost.BrowserPort > 0 && accounts.Length > 0;
        var now = Environment.TickCount64;
        if (_analysisRead != null || !(changed || force || now >= _nextAnalysisRead)) return;
        var request = _analysisRead = new CancellationTokenSource();
        _ = ReadAnalysisAsync(accounts, day, request, force || now >= _nextAnalysisPicksRead);
    }

    private async Task ReadAnalysisAsync(Account[] accounts, DateTime day, CancellationTokenSource request, bool readPicks)
    {
        try
        {
            var rows = await DesktopRunHistory.ReadDayAsync(accounts, day);
            if (request.IsCancellationRequested) return;
            if (rows == null)
            {
                AnalysisSummary.Text = "运行记录暂不可用";
                return;
            }
            _analysisRuns = rows;
            _analysisLoaded = true;
            RenderAnalysisRows();
            if (!readPicks) return;
            var items = await DesktopRunHistory.ReadPickedItemsAsync(accounts, day, request.Token);
            if (request.IsCancellationRequested) return;
            var ranked = items.Values.SelectMany(entries => entries)
                .GroupBy(item => item.Key, StringComparer.Ordinal)
                .Select(group => (Name: group.Key, Count: group.Sum(item => item.Value)))
                .OrderByDescending(item => item.Count).ThenBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
            double maximum = Math.Max(1, ranked.FirstOrDefault().Count);
            var totals = ranked.Select((item, index) => new AnalysisItem(index + 1, item.Name, item.Count,
                Math.Clamp(item.Count / maximum, 0, 1))).ToArray();
            _analysisKindCount = totals.Length;
            _nextAnalysisPicksRead = Environment.TickCount64 + 60_000;
            if (AnalysisPicks.ItemsSource is not AnalysisItem[] previous || !previous.SequenceEqual(totals))
                AnalysisPicks.ItemsSource = totals;
            AnalysisPickKindCount.Text = $"所选日期 · {totals.Length:N0} 种";
            AnalysisEmptyPicks.Text = "所选日期暂无拾取记录";
            AnalysisEmptyPicks.Visibility = totals.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            RenderAnalysisSummary();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            App.AppendErrorLog("DataCenterRunAnalysis", error);
            if (!request.IsCancellationRequested) AnalysisSummary.Text = "读取运行分析失败";
        }
        finally
        {
            if (_analysisRead == request)
            {
                _analysisRead = null;
                _nextAnalysisRead = Environment.TickCount64 + 15_000;
            }
            request.Dispose();
        }
    }

    private void RenderAnalysisSummary()
    {
        int failed = _analysisRuns.Count(DesktopRunHistory.IsFailure);
        AnalysisFailedOnly.Content = $"失败 {failed:N0}";
        AnalysisAllRows.Content = $"全部 {_analysisRuns.Length:N0}";
        AnalysisPickSummary.Text = _analysisLoaded
            ? $"{_analysisRuns.Sum(row => (long)row.Picks):N0} 次拾取" + (AnalysisPicks.ItemsSource == null ? "" : $"  ·  {_analysisKindCount:N0} 种物品")
            : "";
        string outcomes = _analysisLoaded
            ? $"{_analysisRuns.Count(row => row.Run.State == "Finished"):N0} 条完成 · {failed:N0} 条失败" : "";
        AnalysisSummary.Text = _analysisLoaded ? $"{_analysisRuns.Length:N0} 条记录  ·  {outcomes}" : "正在读取运行记录…";
        AnalysisSummary.ToolTip = outcomes.Length == 0 ? null : outcomes;
        AutomationProperties.SetHelpText(AnalysisSummary, outcomes);
    }

    private void RenderAnalysisRows()
    {
        bool failedOnly = AnalysisFailedOnly.IsChecked == true;
        var candidates = failedOnly ? _analysisRuns.Where(DesktopRunHistory.IsFailure).ToArray() : _analysisRuns;
        var rows = failedOnly || AnalysisAllRows.IsChecked == true ? candidates : candidates.Take(AnalysisPreviewRows).ToArray();
        string? targetId = _openAnalysisRunId;
        DesktopRunHistory.Entry? selected;
        _syncingAnalysis = true;
        try
        {
            if (targetId != null && rows.Length < candidates.Length &&
                !rows.Any(row => row.Run.RunId == targetId) && candidates.Any(row => row.Run.RunId == targetId))
            {
                AnalysisAllRows.IsChecked = true;
                ApplyAnalysisLayout();
                rows = candidates;
            }
            selected = rows.FirstOrDefault(row => row.Run.RunId == (targetId ?? _analysisRun?.Run.RunId));
            if (selected != null) _openAnalysisRunId = null;
            if (AnalysisRuns.ItemsSource is not DesktopRunHistory.Entry[] previous || !previous.SequenceEqual(rows))
                AnalysisRuns.ItemsSource = rows;
            AnalysisRuns.SelectedItem = ((DesktopRunHistory.Entry[])AnalysisRuns.ItemsSource)
                .FirstOrDefault(row => row.Run.RunId == selected?.Run.RunId);
            if (targetId != null && AnalysisRuns.SelectedItem is { } item) AnalysisRuns.ScrollIntoView(item);
        }
        finally { _syncingAnalysis = false; }
        AnalysisEmptyRuns.Text = failedOnly ? "所选日期没有失败记录" : "所选日期暂无运行记录";
        AnalysisEmptyRuns.Visibility = _analysisLoaded && rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderAnalysisSummary();
        if (_analysisRun?.Run.RunId != selected?.Run.RunId) SetAnalysisRun(selected);
        else if (_analysisRun != null && _analysisDetailRead == null &&
            (AnalysisRoutes.ItemsSource == null || _resumeAnalysisDetail))
            StartAnalysisDetailRead(_analysisRun, includeRoutes: AnalysisRoutes.ItemsSource == null);
    }

    private void AnalysisRuns_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_analysisReady || _syncingAnalysis || e.Source != AnalysisRuns) return;
        SetAnalysisRun(AnalysisRuns.SelectedItem as DesktopRunHistory.Entry);
    }

    private void CloseAnalysisDetails_Click(object sender, RoutedEventArgs e)
    {
        AnalysisRuns.SelectedItem = null;
        AnalysisRuns.Focus();
    }

    private void SetAnalysisRun(DesktopRunHistory.Entry? row)
    {
        _analysisDetailRead?.Cancel();
        _analysisDetailRead = null;
        _analysisRun = row;
        AnalysisDetailsPanel.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        AnalysisDetailsRow.Height = row == null ? new GridLength(0) : new GridLength(0.88, GridUnitType.Star);
        _analysisLogLimit = 200;
        AnalysisRoutes.ItemsSource = null;
        AnalysisMoreLog.Visibility = Visibility.Collapsed;
        AnalysisDetail.Text = row == null ? "选择一条运行记录查看路线和日志。"
            : $"{row.Caption} · {row.Group} · {row.Status} · {row.StartTime}";
        AnalysisLog.Text = row == null ? "" : "正在读取日志原文…";
        if (row != null) StartAnalysisDetailRead(row, includeRoutes: true);
    }

    private void AnalysisMoreLog_Click(object sender, RoutedEventArgs e)
    {
        if (_analysisRun == null) return;
        _analysisLogLimit += 200;
        StartAnalysisDetailRead(_analysisRun, includeRoutes: false);
    }

    private void StartAnalysisDetailRead(DesktopRunHistory.Entry row, bool includeRoutes)
    {
        if (!_refreshTick.Visible || !AnalysisTab.IsSelected || !IsVisible) return;
        _resumeAnalysisDetail = false;
        _analysisDetailRead?.Cancel();
        var request = _analysisDetailRead = new CancellationTokenSource();
        AnalysisMoreLog.Visibility = Visibility.Collapsed;
        _ = ReadAnalysisDetailAsync(row, request, _analysisLogLimit, includeRoutes);
    }

    private async Task ReadAnalysisDetailAsync(DesktopRunHistory.Entry row, CancellationTokenSource request,
        int logLimit, bool includeRoutes)
    {
        double offset = includeRoutes ? 0 : AnalysisLog.VerticalOffset;
        try
        {
            if (includeRoutes)
            {
                var routes = await RunRecordStore.QueryRoutesAsync(row.Run.RunId, request.Token);
                if (request.IsCancellationRequested) return;
                AnalysisRoutes.ItemsSource = routes.Select(route => new AnalysisRoute(
                    DesktopRunHistory.At(route.StartAtMs).ToString("HH:mm:ss"), route.Name,
                    DesktopRunHistory.StatusText(route.State), route.PickCount)).ToArray();
            }
            var lines = await DesktopRunHistory.ReadLogAsync(row, logLimit + 1, request.Token);
            if (request.IsCancellationRequested) return;
            AnalysisLog.Text = lines == null ? "暂时无法读取日志索引。" :
                lines.Length == 0 ? "这条运行记录暂无已归属的日志原文。" : DesktopRunHistory.FormatLog(lines.Take(logLimit));
            AnalysisLog.ScrollToVerticalOffset(offset);
            AnalysisMoreLog.Visibility = lines?.Length > logLimit ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            App.AppendErrorLog("DataCenterRunAnalysisDetail", error);
            if (!request.IsCancellationRequested) AnalysisLog.Text = "读取运行明细失败。";
        }
        finally
        {
            if (_analysisDetailRead == request) _analysisDetailRead = null;
            request.Dispose();
        }
    }

    private void CancelAnalysis()
    {
        _analysisRead?.Cancel();
        _analysisRead = null;
        _resumeAnalysisDetail |= _analysisDetailRead != null;
        _analysisDetailRead?.Cancel();
        _analysisDetailRead = null;
        _nextAnalysisRead = 0;
    }

    private void ShowRunAnalysis(string accountId, GroupRunView? run)
    {
        if (AccountScope.Accounts(App.Config).All(account => account.Id != accountId)) return;
        AnalysisRecent.IsChecked = true;
        AnalysisDay.SelectedDate = run?.StartedAt.Date ?? DateTime.Today;
        _openAnalysisRunId = run?.RunId;
        if (Window.GetWindow(this) is MainWindow window) window.NavigateToAccountData(accountId);
        else OnPageActivated(accountId);
        DataTabs.SelectedItem = AnalysisTab;
        RefreshAnalysis(force: true);
    }

    internal void OpenRunAnalysisFromNavigation()
    {
        DataTabs.SelectedItem = AnalysisTab;
        if (AnalysisOpenBrowser.IsEnabled && AnalysisAccounts().Length != 0)
            AnalysisOpenBrowser_Click(this, new RoutedEventArgs());
    }

    private void AnalysisYesterday_Click(object sender, RoutedEventArgs e)
        => AnalysisDay.SelectedDate = DateTime.Today.AddDays(-1);

    internal void ShowLogRun(DesktopRunHistory.Entry entry)
    {
        if (!AnalysisAccounts().Any(a => a.Id == entry.AccountId && LanAgentLogs.RecordAccountFor(a) == entry.Run.Account)) return;
        DataTabs.SelectedItem = AnalysisTab;
        AnalysisRecent.IsChecked = true;
        AnalysisDay.SelectedDate = DesktopRunHistory.At(entry.Run.StartAtMs).Date;
        _openAnalysisRunId = entry.Run.RunId;
        RefreshAnalysis(force: true);
    }

    private void AnalysisOpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        var accountId = _analysisRun?.AccountId ?? _focusedAccountId ?? AnalysisAccounts().FirstOrDefault()?.Id;
        if (accountId == null || WebHost.BrowserPort <= 0 || !AnalysisAccounts().Any(a => a.Id == accountId)) return;
        OpenBrowserAnalysis(accountId, AnalysisDay.SelectedDate ?? DateTime.Today, _analysisRun);
    }

    internal static void OpenBrowserAnalysis(string accountId, DateTime date, DesktopRunHistory.Entry? entry)
    {
        if (WebHost.BrowserPort <= 0 || !AccountScope.Accounts().Any(a => a.Id == accountId)) return;
        string address = $"http://127.0.0.1:{WebHost.BrowserPort}/#/ledger/{Uri.EscapeDataString(accountId)}";
        string day = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        address += "?date=" + day;
        if (entry is { } row) address += "&group=" + Uri.EscapeDataString(row.Group) + "&run=" + Uri.EscapeDataString(row.Run.RunId);
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Exception error) { App.AppendErrorLog("OpenRunAnalysis", error); }
    }
}
