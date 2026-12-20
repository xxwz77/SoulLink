using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class RunLogPage : UserControl
{
    private sealed record Option(string Id, string Label, string Source = "");
    private sealed record Row(DesktopRunHistory.Entry Entry, long At, string Kind, string Tone, string Message, string Detail)
    {
        public string Time => DesktopRunHistory.At(At).ToString("HH:mm:ss");
        public string Description => $"{Time}    {Entry.Caption}    {Entry.Group}    {Kind}\n{Detail}";
    }

    private readonly DesktopPageRefresh _display = new("RunLog", 3);
    private CancellationTokenSource? _read;
    private bool _sync = true;
    private bool _scopeChanged;
    private string? _ownerId;
    private string? _runId;
    private string _query = "";
    private int _limit = 200;
    private int _runsLimit = 15;
    private Option[] _sources = [];
    private DesktopRunHistory.Entry[] _entries = [];
    private readonly Dictionary<string, (DesktopRunHistory.Entry Entry, Row[] Rows, bool More, long Expiry)> _finished = new();

    public RunLogPage()
    {
        InitializeComponent();
        Day.DisplayDateEnd = Day.SelectedDate = DateTime.Today;
        foreach (var (level, label) in new[]
        {
            (BgiLogLevel.Critical, "致命"), (BgiLogLevel.Error, "错误"), (BgiLogLevel.Warning, "警告"),
            (BgiLogLevel.Information, "信息"), (BgiLogLevel.Debug, "调试"), (BgiLogLevel.Trace, "跟踪"),
            (BgiLogLevel.Unclassified, "未标注")
        })
        {
            var check = new CheckBox { Tag = level, Content = label, IsChecked = true, Margin = new Thickness(0, 0, 14, 0) };
            check.Click += (_, _) => Reload();
            Levels.Children.Add(check);
        }
        _sync = false;
    }

    internal string? SelectedAccountId => _ownerId;
    internal DateTime SelectedDay => Day.SelectedDate ?? DateTime.Today;
    internal void Refresh() => Reload();

    internal void SetDisplay(DesktopDisplay display)
    {
        if (_display.Update(display, Tick)) Reload(reset: false);
        if (!_display.Visible) { _read?.Cancel(); _finished.Clear(); }
    }

    internal void SetScope(string? accountId, DateTime day)
    {
        _sync = true;
        _ownerId = accountId;
        _runId = null;
        Day.DisplayDateEnd = DateTime.Today;
        Day.SelectedDate = day.Date > DateTime.Today ? DateTime.Today : day.Date;
        _scopeChanged = true;
        _sync = false;
        Reload();
    }

    private static Account[] Accounts() => AccountScope.Accounts()
        .Where(a => !string.IsNullOrWhiteSpace(a.UserName)).ToArray();

    private static Option[] Sources(Account[] accounts) => accounts
        .Select(a => new Option(a.Id, a.Caption, LanAgentLogs.RecordAccountFor(a))).ToArray();

    private void Tick()
    {
        if (!_display.Visible || !IsVisible) return;
        Day.DisplayDateEnd = DateTime.Today;
        if (!_sources.SequenceEqual(Sources(Accounts()))) Reload();
        else if (_read == null && Follow.IsChecked == true && Day.SelectedDate == DateTime.Today)
            Reload(reset: false);
    }

    private void Owner_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_sync) return;
        if (sender == Owner) _ownerId = (Owner.SelectedItem as Option)?.Id is { Length: > 0 } id ? id : null;
        _runId = null;
        Reload();
    }

    private void Run_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_sync) return;
        _runId = (Run.SelectedItem as Option)?.Id is { Length: > 0 } id ? id : null;
        Reload();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e) { if (!_sync) Reload(); }
    private void Follow_Click(object sender, RoutedEventArgs e) { if (Follow.IsChecked == true) Reload(reset: false); }
    private void More_Click(object sender, RoutedEventArgs e)
    {
        _finished.Clear();
        _limit += 200;
        _runsLimit += 15;
        Reload(reset: false);
    }

    private void Search_Click(object sender, RoutedEventArgs e)
    {
        _query = Query.Text.Trim();
        Reload();
    }
    private void Query_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Search_Click(sender, e);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _sync = true;
        Query.Text = _query = "";
        Events.IsChecked = Follow.IsChecked = true;
        SetLevels(BgiLogLevel.All);
        SetScope(null, DateTime.Today);
    }
    private void Warnings_Click(object sender, RoutedEventArgs e)
        => SetLevels(BgiLogLevel.Warning | BgiLogLevel.Error | BgiLogLevel.Critical);
    private void AllLevels_Click(object sender, RoutedEventArgs e) => SetLevels(BgiLogLevel.All);
    private void SetLevels(BgiLogLevel levels)
    {
        foreach (CheckBox check in Levels.Children)
            check.IsChecked = (levels & (BgiLogLevel)check.Tag) != 0;
        if (!_sync) Reload();
    }

    private void Reload(bool reset = true)
    {
        if (_sync || !_display.Visible) return;
        _read?.Cancel();
        var accounts = Accounts();
        var options = Sources(accounts);
        var changed = !_sources.SequenceEqual(options);
        _sync = true;
        if (changed || Owner.ItemsSource == null)
        {
            _sources = options;
            Owner.ItemsSource = options.Prepend(new Option("", "全部账号")).ToArray();
        }
        Owner.SelectedItem = Owner.Items.OfType<Option>().FirstOrDefault(o => o.Id == (_ownerId ?? ""));
        if (_ownerId != null) accounts = accounts.Where(a => a.Id == _ownerId).ToArray();
        // Navigation can set the filters before the tab is visible.
        if (reset || changed || _scopeChanged)
        {
            _scopeChanged = false;
            _finished.Clear();
            _limit = 200;
            _runsLimit = 15;
            _entries = [];
            Run.ItemsSource = null;
            Rows.ItemsSource = null;
            Count.Text = "—";
            More.Visibility = Visibility.Collapsed;
            Notice.Text = "正在读取运行记录…";
        }
        _sync = false;
        bool raw = Raw.IsChecked == true;
        Heading.Text = raw ? "日志原文" : "日志事件";
        OpenBrowser.IsEnabled = WebHost.BrowserPort > 0 && accounts.Length > 0;
        var levels = Levels.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
            .Aggregate(BgiLogLevel.None, (mask, c) => mask | (BgiLogLevel)c.Tag);
        var request = _read = new CancellationTokenSource();
        _ = ReadAsync(accounts, Day.SelectedDate ?? DateTime.Today, raw, levels, request);
    }

    private async Task ReadAsync(Account[] accounts, DateTime day, bool raw, BgiLogLevel levels, CancellationTokenSource request)
    {
        try
        {
            var entries = await DesktopRunHistory.ReadDayAsync(accounts, day);
            if (request.IsCancellationRequested || !_sources.SequenceEqual(Sources(Accounts()))) return;
            if (entries == null) { Notice.Text = "运行记录暂不可用"; return; }
            _entries = entries;
            var choices = entries.Select(r => new Option(r.Run.RunId, $"{r.StartTime}  {r.Caption} · {r.Group}"))
                .Prepend(new Option("", "全部运行")).ToArray();
            if (Run.ItemsSource is not Option[] old || !old.SequenceEqual(choices))
            {
                _sync = true;
                Run.ItemsSource = choices;
                Run.SelectedItem = choices.FirstOrDefault(o => o.Id == (_runId ?? ""));
                _sync = false;
            }

            var runs = entries.Where(r => _runId == null || r.Run.RunId == _runId).ToArray();
            var rows = new List<Row>();
            bool more = runs.Length > _runsLimit;
            if (levels != BgiLogLevel.None)
            {
                foreach (var run in runs.Take(_runsLimit))
                {
                    request.Token.ThrowIfCancellationRequested();
                    if (_finished.TryGetValue(run.Run.RunId, out var cached) && run == cached.Entry && cached.Expiry > Environment.TickCount64)
                    {
                        rows.AddRange(cached.Rows);
                        more |= cached.More;
                        continue;
                    }
                    int start = rows.Count;
                    bool clipped = false;
                    if (raw)
                    {
                        var lines = await DesktopRunHistory.ReadLogAsync(run, _limit + 1, request.Token, levels: levels);
                        request.Token.ThrowIfCancellationRequested();
                        if (lines == null) { Notice.Text = "日志索引暂不可用"; return; }
                        clipped = lines.Length > _limit;
                        more |= clipped;
                        foreach (var line in lines.Take(_limit))
                            rows.Add(new(run, line.tsMs, "原文", "Raw", line.text.Length == 0 ? line.detail : line.text,
                                line.detail.Length == 0 ? line.text : line.text + Environment.NewLine + line.detail));
                    }
                    else
                    {
                        var events = await OverviewPage.ReadHistoryEventsAsync(run, request.Token);
                        request.Token.ThrowIfCancellationRequested();
                        foreach (var item in events.Where(item => (item.Level & levels) != 0))
                            rows.Add(new(run, item.Timestamp, item.Kind, item.Tone, item.Message, item.Tooltip));
                    }
                    // Live runs stay fresh. Avoid repeatedly reading every completed run on each visible tick.
                    if (run.Run.EndAtMs != null && _finished.Count < 32 && rows.Count - start <= 500)
                        _finished[run.Run.RunId] = (run, rows.GetRange(start, rows.Count - start).ToArray(), clipped, Environment.TickCount64 + 60_000);
                }
            }
            if (request.IsCancellationRequested || !_sources.SequenceEqual(Sources(Accounts()))) return;
            var matches = rows.Where(row => row.Detail.Contains(_query, StringComparison.CurrentCultureIgnoreCase))
                .OrderByDescending(row => row.At).Take(_limit + 1).ToArray();
            more |= matches.Length > _limit;
            var shown = matches.Take(_limit).ToArray();
            if (Rows.ItemsSource is not Row[] previous || !previous.SequenceEqual(shown))
            {
                var selected = Rows.SelectedItem as Row;
                Rows.ItemsSource = shown;
                if (selected != null) Rows.SelectedItem = shown.FirstOrDefault(r => r == selected);
                if (Follow.IsChecked == true && shown.Length > 0) Rows.ScrollIntoView(shown[0]);
            }
            Count.Text = shown.Length.ToString("N0");
            More.Visibility = more && levels != BgiLogLevel.None ? Visibility.Visible : Visibility.Collapsed;
            Notice.Text = accounts.Length == 0 ? "当前范围没有可查看的账号" :
                levels == BgiLogLevel.None ? "请勾选要显示的日志等级" :
                shown.Length == 0 ? (more ? "已读取的记录中没有匹配项，可加载更多" : "没有符合筛选条件的日志") :
                $"已显示 {shown.Length:N0} 条" + (more ? "  ·  搜索范围为已读取的记录" : "");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.AppendErrorLog("RunLogRead", ex);
            if (!request.IsCancellationRequested) Notice.Text = "读取日志失败，请重新搜索。";
        }
        finally
        {
            if (_read == request) _read = null;
            request.Dispose();
        }
    }

    private void Rows_Changed(object sender, SelectionChangedEventArgs e)
    {
        var row = Rows.SelectedItem as Row;
        Details.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        DetailText.Text = row?.Description ?? "";
    }

    private void Inspect_Click(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not Row row || Window.GetWindow(this) is not MainWindow window) return;
        if (!_sources.SequenceEqual(Sources(Accounts()))) { Reload(); return; }
        window.NavigateToAccountData(row.Entry.AccountId);
        window.DataCenterView.ShowLogRun(row.Entry);
    }

    private void OpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (!_sources.SequenceEqual(Sources(Accounts()))) { Reload(); return; }
        var entry = (Rows.SelectedItem as Row)?.Entry ?? _entries.FirstOrDefault(r => r.Run.RunId == _runId);
        var accountId = entry?.AccountId ?? _ownerId ?? _entries.FirstOrDefault()?.AccountId ?? _sources.FirstOrDefault()?.Id;
        if (accountId == null || !_sources.Any(o => o.Id == accountId)) return;
        DataCenterPage.OpenBrowserAnalysis(accountId, Day.SelectedDate ?? DateTime.Today, entry);
    }
}
