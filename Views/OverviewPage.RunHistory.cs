using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private DesktopRunHistory.Entry[] _overviewRuns = [];
    private (string Id, string Source, string Caption)[] _historyAccounts = [];
    private Dictionary<string, Dictionary<string, long>>? _pickedItems;
    private Dictionary<string, MiyousheStore.OverviewSignIn>? _signInStates;
    private DateTime _historyDay;
    private bool _followToday = true;

    private void OverviewDay_Changed(object sender, SelectionChangedEventArgs e)
    {
        _followToday = (OverviewDay.SelectedDate ?? DateTime.Today) == DateTime.Today;
        if (!_refresh.Visible || OverviewDay.SelectedDate == _historyDay) return;
        ClearLogSelection();
        RefreshOverviewHistory(GetOverviewAccounts(App.Config), true);
    }
    private DateTime _signInDay;
    private bool _historyLoaded;
    private long _nextHistoryRead;
    private long _nextRollupRead;
    private long _nextSignInRead;
    private CancellationTokenSource? _historyRead;
    private CancellationTokenSource? _logRead;
    private CancellationTokenSource? _signInRead;
    private string? _lastOverviewAccountId;
    private string? _liveLogAccountId;
    private BgiLogCenter.CurrentGroupLog? _liveGroup;
    private DesktopRunHistory.Entry? _historySelection;
    private int _historyLogLimit;
    private int _rawLogLimit;
    private RouteRecord? _rawRoute;
    private string _historyTitle = "";
    private bool _syncingHistory;
    private bool _manualHistorySelection;
    private (string Id, BgiLogCenter.CurrentGroupLog? Group)[] _observedGroups = [];
    private bool _historyChangedDuringRead;
    private bool _showRawLog;
    private bool _structuredLogHasMore;
    private bool _rawLogHasMore;
    private BgiLogLevel _historyRenderedLevels = BgiLogLevel.All;

    private sealed record OverviewHistoryRow(string AccountId, string Owner, string Caption,
        DesktopRunHistory.Entry? Entry, BgiLogCenter.CurrentGroupLog? Live)
    {
        public string StartTime => Entry?.StartTime ?? (Live!.StartedAt == DateTime.MinValue ? "—" : Live.StartedAt.ToString("HH:mm:ss"));
        public string Group => Live?.Name ?? Entry!.Group;
        public string Status => Live?.State switch
        {
            "Paused" => "已暂停",
            "Stopping" => "正在停止",
            "Running" => "运行中",
            _ => Entry!.Status
        };
        public string State => Live?.State ?? Entry!.Run.State;
        public string AccessibleName => $"{Owner} · {StartTime}，{Caption}，{Group}，{Status}";
    }

    // Preserve the stored history. A reconnect can report an active group before the next database read.
    private OverviewHistoryRow[] DisplayRuns(Account[] accounts, Account? selected, DesktopRunHistory.Entry[] rows)
    {
        var owners = accounts.DistinctBy(account => account.Id).ToDictionary(a => a.Id, StringComparer.Ordinal);
        var live = _observedGroups.Where(pair => _historyDay == DateTime.Today && pair.Group != null &&
                owners.ContainsKey(pair.Id) && (selected == null || selected.Id == pair.Id))
            .ToDictionary(pair => pair.Id, pair => pair.Group!, StringComparer.Ordinal);
        var active = new List<OverviewHistoryRow>();
        var history = new List<OverviewHistoryRow>(rows.Length);
        foreach (var row in rows)
        {
            string owner = owners.TryGetValue(row.AccountId, out var account) ? AccountShortName(account) : row.Caption;
            if (live.TryGetValue(row.AccountId, out var current) && current.MatchesActiveRecord(row.Run))
            {
                active.Add(new(row.AccountId, owner, row.Caption, row, current));
                live.Remove(row.AccountId);
            }
            else history.Add(new(row.AccountId, owner, row.Caption, row, null));
        }
        foreach (var (id, current) in live)
            active.Add(new(id, AccountShortName(owners[id]), owners[id].Caption, null, current));
        return [.. active.OrderByDescending(row => row.Live!.StartedAt), .. history];
    }

    internal sealed record OverviewLogEvent(long Timestamp, string Kind, string Message, string Tone, string Detail = "",
        RouteRecord? Route = null, BgiLogLevel Level = BgiLogLevel.Information)
    {
        public string Time => DesktopRunHistory.At(Timestamp).ToString("HH:mm:ss");
        public string Tooltip => Detail.Length == 0 || Detail == Message ? Message : Message + Environment.NewLine + Detail;
    }


    private void SetOverviewScope(string? accountId)
    {
        if (_selectedAccountId == accountId) return;
        if (accountId != null) _lastOverviewAccountId = accountId;
        _selectedAccountId = accountId;
        ClearLogSelection();
        RefreshOverview();
    }

    private void Rollup_Click(object sender, RoutedEventArgs e)
    {
        var accounts = GetOverviewAccounts(App.Config);
        SetOverviewScope(_selectedAccountId != null ? null :
            (accounts.FirstOrDefault(account => account.Id == _lastOverviewAccountId) ?? accounts.FirstOrDefault())?.Id);
    }

    private void RefreshOverviewHistory(Account[] accounts, bool force = false)
    {
        var now = Environment.TickCount64;
        var today = DateTime.Today;
        if (OverviewDay.DisplayDateEnd != today) OverviewDay.DisplayDateEnd = today;
        var day = _followToday ? today : OverviewDay.SelectedDate ?? today;
        if (OverviewDay.SelectedDate != day)
        {
            OverviewDay.SelectedDate = day;
            return;
        }
        var sources = accounts.Select(account => (account.Id, LanAgentLogs.RecordAccountFor(account), account.Caption)).ToArray();
        bool changed = day != _historyDay || !sources.SequenceEqual(_historyAccounts);
        if (changed)
        {
            _historyRead?.Cancel();
            _historyRead = null;
            _signInRead?.Cancel();
            _signInRead = null;
            _nextSignInRead = 0;
            _historyAccounts = sources;
            _historyDay = day;
            _historyLoaded = false;
            _overviewRuns = [];
            _pickedItems = null;
            _nextRollupRead = 0;
            if (_liveLogAccountId is { } live && (day < today || accounts.All(account => account.Id != live)) ||
                _historySelection is { } historical && accounts.All(account => account.Id != historical.AccountId))
                ClearLogSelection();
        }
        if (day == today)
        {
            var groups = accounts.Select(a => (a.Id, BgiLogCenter.OverviewGroupLog(AccountStateCenter.Get(a.Id)))).ToArray();
            if (!_observedGroups.SequenceEqual(groups))
            {
                _observedGroups = groups;
                _nextHistoryRead = _nextRollupRead = 0;
                _historyChangedDuringRead = _historyRead != null;
            }
        }
        RenderOverviewHistory(accounts);
        RefreshSignIn(accounts, today, force);
        if (_historyRead != null || !(changed || force || now >= _nextHistoryRead)) return;
        var request = _historyRead = new CancellationTokenSource();
        bool readRollup = force || now >= _nextRollupRead;
        _ = ReadOverviewHistoryAsync(accounts, day, request, readRollup);
    }

    private async Task ReadOverviewHistoryAsync(Account[] accounts, DateTime day, CancellationTokenSource request, bool readRollup)
    {
        try
        {
            var rows = await DesktopRunHistory.ReadDayAsync(accounts, day);
            if (request.IsCancellationRequested || !_refresh.Visible) return;
            if (rows != null)
            {
                _overviewRuns = rows;
                _historyLoaded = true;
                RenderOverviewHistory(accounts);
                if (_cardsVisible || day < DateTime.Today) UpdateAccountRows(accounts, DogfoodRecordReader.CurrentBusinessDay());
            }
            if (readRollup)
            {
                var items = await DesktopRunHistory.ReadPickedItemsAsync(accounts, day, request.Token);
                if (request.IsCancellationRequested || !_refresh.Visible) return;
                _pickedItems = items;
                _nextRollupRead = Environment.TickCount64 + 60_000;
                RenderOverviewHistory(accounts);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { App.AppendErrorLog("OverviewRunHistory", error); }
        finally
        {
            if (_historyRead == request)
            {
                _historyRead = null;
                _nextHistoryRead = _historyChangedDuringRead ? 0 : Environment.TickCount64 + 12_000;
                _historyChangedDuringRead = false;
            }
            request.Dispose();
        }
    }

    private void RenderOverviewHistory(Account[] accounts)
    {
        var selected = accounts.FirstOrDefault(account => account.Id == _selectedAccountId);
        var rows = _overviewRuns.Where(row => selected == null || row.AccountId == selected.Id).ToArray();
        string period = _historyDay == DateTime.Today ? "今日运行" : "历史快照";
        RollupScope.Text = period + " · " + (selected?.Caption ?? "全部会话");
        RollupReturn.Text = selected != null ? "返回总览 ↩" :
            accounts.Length == 0 ? "" : $"{accounts.Length} 个账号";
        RollupButton.IsEnabled = accounts.Length > 0;
        AutomationProperties.SetName(RollupButton, selected == null ? period + "，全部会话，查看单个账号" : period + "，返回全部会话");
        RollupPicks.Text = _historyLoaded ? rows.Sum(row => (long)row.Picks).ToString("N0") : "—";
        if (IncomeMode.IsChecked == true)
        {
            var counts = rows.GroupBy(row => row.AccountId).ToDictionary(group => group.Key, group => group.Sum(row => (long)row.Picks));
            var picks = accounts.Where(account => counts.ContainsKey(account.Id))
                .Select(account => new IncomePickLine(DescribeAccount(account), $"{counts[account.Id]:N0} 次")).ToArray();
            ShowRows(IncomePickRows, picks);
            IncomePicksTitle.Text = _historyDay == DateTime.Today ? "拾取次数" : $"拾取次数 · {_historyDay:yyyy-MM-dd}";
            IncomePicksEmpty.Visibility = picks.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            IncomePicksEmpty.Text = _historyLoaded ? "暂无拾取记录" : "正在读取运行记录…";
        }
        RollupKinds.Text = _pickedItems == null ? "—" : accounts.Where(account => selected == null || account.Id == selected.Id)
            .SelectMany(account => _pickedItems.TryGetValue(account.Id, out var items) ? items.Keys.AsEnumerable() : Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).Count().ToString("N0");
        var displayRows = DisplayRuns(accounts, selected, rows);
        RollupRuns.Text = _historyLoaded ? displayRows.Length.ToString("N0") : "—";
        RollupCompleted.Text = _historyLoaded ? rows.Count(row => row.Run.State == "Finished").ToString("N0") : "—";
        HistoryEmpty.Text = _historyLoaded ? "暂无运行记录" : "正在读取运行记录…";
        HistoryEmpty.Visibility = displayRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        OverviewGroupHeading.Text = _historyDay == DateTime.Today ? "当前配置组" : "最近配置组";
        MonitorGroupHeading.Text = "BetterGI / " + OverviewGroupHeading.Text;
        if (!_logHidden && !_manualHistorySelection && FollowLog.IsChecked == true &&
            displayRows.FirstOrDefault(row => row.Live != null) is { Live: { } active } current &&
            (_liveLogAccountId != current.AccountId || _liveGroup != active))
            SetLiveSelection(current.AccountId, active);
        _syncingHistory = true;
        try
        {
            ShowRows(HistoryList, displayRows);
            var currentRows = (OverviewHistoryRow[])HistoryList.ItemsSource;
            HistoryList.SelectedItem = currentRows.FirstOrDefault(row =>
                (_historySelection != null && row.AccountId == _historySelection.AccountId &&
                    row.Entry?.Run.RunId == _historySelection.Run.RunId) ||
                (_liveLogAccountId == row.AccountId && row.Live != null && row.Live == _liveGroup));
        }
        finally { _syncingHistory = false; }
        if (_liveLogAccountId != null) RefreshLiveLog();
        else if (_historySelection == null && !_logHidden)
        {
            if (displayRows.FirstOrDefault() is { } first)
            {
                if (HistoryList.Items.Count > 0)
                {
                    _syncingHistory = true;
                    try { HistoryList.SelectedIndex = 0; }
                    finally { _syncingHistory = false; }
                }
                if (first.Live is { } live)
                {
                    SetLiveSelection(first.AccountId, live);
                    RefreshLiveLog();
                }
                else SelectRunLog(first.Entry!);
            }
            else
            {
                LogAccount.Text = "运行日志";
                SetStructuredLog([], _historyLoaded ? "当前日期没有可查看的运行记录。" : "正在读取运行记录…");
            }
        }
    }

    private void OpenCurrentLog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        if (_selectedAccountId != null && _selectedAccountId != id) SetOverviewScope(id);
        if (_historyDay < DateTime.Today)
        {
            if (_overviewRuns.FirstOrDefault(row => row.AccountId == id) is not { } recorded) return;
            SelectRunLog(recorded);
            if (_logHidden) HideLog_Click(this, new RoutedEventArgs());
            RenderOverviewHistory(GetOverviewAccounts(App.Config));
        }
        else if (BgiLogCenter.OverviewGroupLog(AccountStateCenter.Get(id)) is { } current)
            SelectLiveLog(id, current);
        else return;
        LogContent.BringIntoView();
    }

    private void SelectLiveLog(string accountId, BgiLogCenter.CurrentGroupLog group)
    {
        SetLiveSelection(accountId, group);
        _manualHistorySelection = true;
        if (_logHidden) HideLog_Click(this, new RoutedEventArgs());
        RenderOverviewHistory(GetOverviewAccounts(App.Config));
    }

    private void SetLiveSelection(string accountId, BgiLogCenter.CurrentGroupLog group)
    {
        ClearLogSelection();
        _liveLogAccountId = accountId;
        _liveGroup = group;
        FollowLog.IsEnabled = true;
        ToggleLogRawButton.Visibility = Visibility.Visible;
    }

    private void RefreshLiveLog()
    {
        if (_logHidden || _liveLogAccountId is not { } id || _liveGroup is not { } live ||
            GetOverviewAccounts(App.Config).FirstOrDefault(account => account.Id == id) is not { } account) return;
        LogAccount.Text = $"实时日志 · {DescribeAccount(account)} · {live.Name}";
        var state = AccountStateCenter.Get(id);
        var current = BgiLogCenter.OverviewGroupLog(state);
        if (current == null || !string.Equals(current.Name, live.Name, StringComparison.OrdinalIgnoreCase) ||
            live.RunId != null && current.RunId != null && live.RunId != current.RunId ||
            live.StartedAt != DateTime.MinValue && current.StartedAt != DateTime.MinValue && live.StartedAt != current.StartedAt)
        {
            var ended = _overviewRuns.FirstOrDefault(row => row.AccountId == id &&
                row.Run.State != "Running" && live.IsRecord(row.Run));
            if (ended != null)
            {
                _liveLogAccountId = null;
                _historySelection = ended;
                FollowLog.IsEnabled = false;
                _historyLogLimit = 200;
                StartHistoryLogRead(ended);
                return;
            }
            LogAccount.Text = $"实时日志已结束 · {account.Caption} · {live.Name}";
            return;
        }
        _liveGroup = current with
        {
            RunId = current.RunId ?? live.RunId,
            StartedAt = current.StartedAt == DateTime.MinValue ? live.StartedAt : current.StartedAt
        };
        if (_liveGroup.StartedAt == DateTime.MinValue)
        {
            SetStructuredLog([], "正在等待数据中心确认当前配置组的起始日志。");
            LogText.Text = "正在等待数据中心确认当前配置组的起始日志。";
            return;
        }
        RefreshLog(account, state, BgiLogCenter.ReadOverviewGroupTail(state, _liveGroup));
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingHistory || e.Source != HistoryList || HistoryList.SelectedItem is not OverviewHistoryRow row) return;
        if (row.Live is { } live) SelectLiveLog(row.AccountId, live);
        else SelectRunLog(row.Entry!);
        _manualHistorySelection = true;
    }

    private void SelectRunLog(DesktopRunHistory.Entry row)
    {
        var current = _historyDay == DateTime.Today ? BgiLogCenter.OverviewGroupLog(AccountStateCenter.Get(row.AccountId)) : null;
        if (current?.MatchesActiveRecord(row.Run) == true)
        {
            SelectLiveLog(row.AccountId, current);
            return;
        }

        ClearLogSelection();
        _historySelection = row;
        _historyLogLimit = 200;
        StartHistoryLogRead(row);
    }

    private void ToggleLogRaw_Click(object sender, RoutedEventArgs e)
    {
        _showRawLog = !_showRawLog;
        if (_historySelection is { } history)
        {
            if (_showRawLog)
                OpenHistoryRaw(history, (StructuredLogList.SelectedItem as OverviewLogEvent)?.Route);
            else
            {
                _logRead?.Cancel();
                _rawRoute = null;
                LogAccount.Text = _historyTitle;
                UpdateLogMode();
                if (_historyRenderedLevels != _logLevels) StartHistoryLogRead(history, retainOffset: true);
                else if (StructuredLogList.SelectedItem is { } selected) StructuredLogList.ScrollIntoView(selected);
                else if (StructuredLogList.Items.Count == 0) StartHistoryLogRead(history);
            }
            return;
        }
        UpdateLogMode();
        if (_showRawLog && StructuredLogList.SelectedItem is OverviewLogEvent selectedEvent &&
            Array.FindIndex(_scopeEvents, entry => ReferenceEquals(entry, selectedEvent)) is var index &&
            index >= 0 && index < _liveRawRanges.Length)
        {
            _logScroll?.Abort();
            _logScroll = null;
            FollowLog.IsChecked = false;
            var range = _liveRawRanges[index];
            HighlightLogLine(range.Start, range.Length);
            return;
        }
        QueueLogPosition(LogText.VerticalOffset);
    }

    private (int Start, int Length)[] _liveRawRanges = [];

    private void HighlightLogLine(int start, int length)
    {
        LogText.UpdateLayout();
        if (start < 0 || length <= 0 || start + length > LogText.Text.Length) return;
        LogText.Select(start, length);
        var line = LogText.GetLineIndexFromCharacterIndex(start);
        if (line >= 0) LogText.ScrollToLine(line);
    }

    private void ShowRunRaw_Click(object sender, RoutedEventArgs e)
    {
        if (_historySelection is { } history) OpenHistoryRaw(history, null);
    }

    private void OpenHistoryRaw(DesktopRunHistory.Entry history, RouteRecord? route)
    {
        _rawRoute = route;
        _rawLogLimit = 200;
        _rawLogHasMore = false;
        UpdateLogMode();
        StartHistoryLogRead(history);
    }

    private void UpdateLogMode()
    {
        StructuredLogList.Visibility = _showRawLog ? Visibility.Collapsed : Visibility.Visible;
        LogText.Visibility = _showRawLog ? Visibility.Visible : Visibility.Collapsed;
        LogDetailMessage.Visibility = !_showRawLog && LogDetailMessage.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToggleLogRawButton.Content = _showRawLog ? "事件" : "原文";
        ShowRunRawButton.Visibility = _showRawLog && _rawRoute != null ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreHistory.Visibility = (_showRawLog ? _rawLogHasMore : _structuredLogHasMore) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStructuredLog(OverviewLogEvent[] entries, string message)
    {
        _scopeEvents = entries;
        _scopeMessage = message;
        ShowScopeEvents();
    }

    private OverviewLogEvent[] _scopeEvents = [];
    private string _scopeMessage = "";

    private void LogScope_Checked(object sender, RoutedEventArgs e)
    {
        if (_ready) ShowScopeEvents();
    }

    private void ShowScopeEvents()
    {
        // Filter data-center events only. Keep the original array aligned with raw log ranges.
        var entries = LogProblems.IsChecked == true
            ? _scopeEvents.Where(entry => entry.Tone is "Failed" or "Critical" or "Warning").ToArray()
            : LogCompleted.IsChecked == true
                ? _scopeEvents.Where(entry => entry.Tone == "Completed").ToArray() : _scopeEvents;
        StructuredLogList.ItemsSource = entries;
        var message = entries.Length == 0 && _scopeEvents.Length > 0 ? "当前记录中没有符合条件的事件。" : _scopeMessage;
        LogDetailMessage.Text = message;
        LogDetailMessage.Visibility = !_showRawLog && message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static OverviewLogEvent FromLogLevel(long timestamp, BgiLogLevel level, string message, string detail = "")
        => level switch
        {
            BgiLogLevel.Critical => new(timestamp, "致命", message, "Critical", detail, Level: level),
            BgiLogLevel.Error => new(timestamp, "异常", message, "Failed", detail, Level: level),
            BgiLogLevel.Warning => new(timestamp, "警告", message, "Warning", detail, Level: level),
            BgiLogLevel.Information => new(timestamp, "信息", message, "Info", detail, Level: level),
            BgiLogLevel.Debug => new(timestamp, "调试", message, "Debug", detail, Level: level),
            BgiLogLevel.Trace => new(timestamp, "跟踪", message, "Trace", detail, Level: level),
            _ => new(timestamp, "日志", message, "Normal", detail, Level: BgiLogLevel.Unclassified),
        };

    private void LoadMoreHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_historySelection == null) return;
        if (_showRawLog) _rawLogLimit += 200;
        else _historyLogLimit += 200;
        StartHistoryLogRead(_historySelection, retainOffset: true);
    }

    private void StartHistoryLogRead(DesktopRunHistory.Entry row, bool retainOffset = false)
    {
        _logRead?.Cancel();
        var request = _logRead = new CancellationTokenSource();
        FollowLog.IsEnabled = false;
        ToggleLogRawButton.Visibility = Visibility.Visible;
        var account = GetOverviewAccounts(App.Config).FirstOrDefault(account => account.Id == row.AccountId);
        _historyTitle = $"历史日志 · {(account == null ? row.Caption : DescribeAccount(account))} · {row.Group}";
        LogAccount.Text = _showRawLog && _rawRoute != null ? $"路线原文 · {_rawRoute.Name}" : _historyTitle;
        LoadMoreHistory.Visibility = Visibility.Collapsed;
        if (_showRawLog)
        {
            if (_rawLogLimit == 0) _rawLogLimit = 200;
            if (!retainOffset) LogText.Text = "正在读取日志原文…";
            _ = ReadHistoryLogAsync(row, request, _rawLogLimit, retainOffset);
            return;
        }
        if (!retainOffset)
        {
            SetStructuredLog([], "正在读取历史日志…");
        }
        _ = ReadHistoryLogAsync(row, request, _historyLogLimit, retainOffset);
    }

    private async Task ReadHistoryLogAsync(DesktopRunHistory.Entry row, CancellationTokenSource request, int limit, bool retainOffset)
    {
        var levels = _logLevels;
        double rawOffset = retainOffset ? LogText.VerticalOffset : 0;
        double eventOffset = retainOffset ? StructuredLogScroll()?.VerticalOffset ?? 0 : 0;
        try
        {
            if (!_showRawLog)
            {
                var events = await ReadHistoryEventsAsync(row, request.Token);
                if (request.IsCancellationRequested || !_refresh.Visible) return;
                var visible = events.Where(item => (levels & item.Level) != 0).Take(limit + 1).ToArray();
                _structuredLogHasMore = visible.Length > limit;
                var selected = (StructuredLogList.SelectedItem as OverviewLogEvent)?.Route?.RouteId;
                var displayed = visible.Take(limit).ToArray();
                SetStructuredLog(displayed, events.Length == 0 ? "暂无结构化运行事件。" :
                    displayed.Length == 0 ? NoMatchingLogLevels : "");
                _historyRenderedLevels = levels;
                if (selected != null) StructuredLogList.SelectedItem = displayed.FirstOrDefault(item => item.Route?.RouteId == selected);
                StructuredLogScroll()?.ScrollToVerticalOffset(eventOffset);
                UpdateLogMode();
                return;
            }
            var route = _rawRoute;
            var entries = await DesktopRunHistory.ReadLogAsync(row, limit + 1, request.Token, route, levels);
            string? emptyMessage = null;
            bool keptRouteAnchor = false;
            if (entries is { Length: 0 } && levels != BgiLogLevel.All && !request.IsCancellationRequested)
            {
                var any = await DesktopRunHistory.ReadLogAsync(row, 1, request.Token, route);
                if (any is { Length: > 0 })
                {
                    if (route != null)
                    {
                        entries = any;
                        keptRouteAnchor = true;
                    }
                    else emptyMessage = NoMatchingLogLevels;
                }
            }
            if (request.IsCancellationRequested || !_refresh.Visible) return;
            if (keptRouteAnchor) LogAccount.Text += " · 定位行";
            LogText.Text = entries == null ? "暂时无法读取日志索引。"
                : emptyMessage != null ? emptyMessage
                : entries.Length == 0 && route != null ? "没有可确认属于这条路线的原文，可查看「全部原文」。"
                : entries.Length == 0 ? "这条运行记录暂无已归属的日志原文。"
                : DesktopRunHistory.FormatLog(entries.Take(limit));
            if (!retainOffset && route != null && entries is { Length: > 0 })
                HighlightLogLine(0, DesktopRunHistory.FormatLog(entries.Take(1)).Length);
            else LogText.ScrollToVerticalOffset(rawOffset);
            _rawLogHasMore = entries?.Length > limit;
            UpdateLogMode();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            App.AppendErrorLog("OverviewHistoryLog", error);
            if (!request.IsCancellationRequested && _refresh.Visible)
            {
                if (StructuredLogList.Items.Count == 0) SetStructuredLog([], "读取历史日志失败。");
                LogText.Text = "读取历史日志失败。";
            }
        }
        finally
        {
            if (_logRead == request) _logRead = null;
            request.Dispose();
        }
    }

    internal static async Task<OverviewLogEvent[]> ReadHistoryEventsAsync(DesktopRunHistory.Entry entry, CancellationToken token)
    {
        var run = entry.Run;
        var routeQuery = RunRecordStore.QueryRoutesAsync(run.RunId, token);
        var errorQuery = RunRecordStore.QueryErrorsAsync(run.RunId, token);
        await Task.WhenAll(routeQuery, errorQuery).ConfigureAwait(false);
        var routes = routeQuery.Result;
        var errors = errorQuery.Result;
        var events = new List<OverviewLogEvent>(routes.Count + errors.Count + 2);
        if (run.StartAtMs > 0) events.Add(new(run.StartAtMs, "开始", run.GroupName, "Event"));
        events.AddRange(errors.Where(error => error.TsMs > 0).Select(error =>
            FromLogLevel(error.TsMs, BgiLogParser.ClassifyLevel(error.Level),
                error.Message.Length == 0 ? error.ExceptionType : error.Message, error.Detail)));
        foreach (var route in routes)
        {
            long at = route.EndAtMs ?? route.StartAtMs;
            if (at > 0)
                events.Add(HistoryOutcome(at, route.State, route.Name, route.OutcomeDetail) with { Route = route });
        }
        if (run.EndAtMs is > 0)
            events.Add(HistoryOutcome(run.EndAtMs.Value, run.State, run.GroupName, run.Detail));
        return events.OrderBy(item => item.Timestamp).ToArray();
    }

    private static OverviewLogEvent HistoryOutcome(long time, string state, string name, string detail) => state switch
    {
        "Finished" => new(time, "完成", name, "Completed", detail),
        "Failed" => new(time, "失败", name, "Failed", detail, Level: BgiLogLevel.Error),
        "Interrupted" or "Stopped" or "Cancelled" or "Canceled" =>
            new(time, "中断", name, "Warning", detail, Level: BgiLogLevel.Warning),
        "Skipped" => new(time, "跳过", name, "Normal", detail),
        "Running" => new(time, "开始", name, "Event", detail),
        _ => new(time, DesktopRunHistory.StatusText(state), name, "Normal", detail),
    };

    private void ClearLogSelection()
    {
        _logRead?.Cancel();
        _logRead = null;
        _historySelection = null;
        _manualHistorySelection = false;
        _rawRoute = null;
        _rawLogLimit = 0;
        _liveRawRanges = [];
        _liveLogAccountId = null;
        _liveGroup = null;
        _renderedLog = null;
        FollowLog.IsEnabled = false;
        ToggleLogRawButton.Visibility = Visibility.Collapsed;
        _showRawLog = false;
        _structuredLogHasMore = _rawLogHasMore = false;
        LogText.Text = "";
        SetStructuredLog([], "");
        UpdateLogMode();
    }

    private void StopRunHistory()
    {
        if (LogLevelFilterButton.ContextMenu is { } logMenu) logMenu.IsOpen = false;
        _logRead?.Cancel();
        _logRead = null;
        _historyRead?.Cancel();
        _historyRead = null;
        _signInRead?.Cancel();
        _signInRead = null;
        _nextHistoryRead = 0;
        _nextSignInRead = 0;
    }

    private string SignInText(Account account)
    {
        if (!MiyousheModules.AnyEnabled) return "模块未启用";
        if (_signInDay != DateTime.Today || _signInStates == null ||
            !_signInStates.TryGetValue(account.UserName, out var signIn)) return "暂无记录";
        return signIn switch
        {
            { Roles: 0 } => "未取得角色",
            { Roles: var roles, Signed: var signed } when roles == signed => "已签到",
            { Signed: > 0 } => $"{signIn.Signed}/{signIn.Roles} 已签到",
            { Failed: true } => "签到异常",
            _ => "待签到"
        };
    }

    private void RefreshSignIn(Account[] accounts, DateTime day, bool force)
    {
        bool domestic = MiyousheModules.IsEnabled("cn");
        bool overseas = MiyousheModules.IsEnabled("os");
        if (!(domestic || overseas) || _signInRead != null ||
            !force && _signInDay == day && Environment.TickCount64 < _nextSignInRead) return;
        var users = accounts.Select(account => account.UserName).Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        var request = _signInRead = new CancellationTokenSource();
        _ = ReadSignInAsync(users, day, domestic, overseas, request);
    }

    private async Task ReadSignInAsync(string[] users, DateTime day, bool domestic, bool overseas, CancellationTokenSource request)
    {
        try
        {
            var states = users.Length == 0 ? null :
                await MiyousheStore.Shared.ReadOverviewSignInsAsync(users, day, domestic, overseas, request.Token);
            if (request.IsCancellationRequested || !_refresh.Visible) return;
            _signInStates = states;
            _signInDay = day;
            _nextSignInRead = Environment.TickCount64 + 60_000;
            UpdateAccountRows(GetOverviewAccounts(App.Config), DogfoodRecordReader.CurrentBusinessDay());
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_signInRead == request) _signInRead = null;
            request.Dispose();
        }
    }
}
