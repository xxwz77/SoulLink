using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage : UserControl
{
    private enum AgentDelivery { Checking, NotDelivered, Connected, Disconnected, Local }

    private sealed record AccountSummary(string Caption, string Session, AgentDelivery Delivery, string Bgi, bool BgiRunning, string Group,
        string Ending = "—", string DogfoodExp = "—", string DogfoodMora = "—", string MoraIncome = "—",
        string Primogems = "—", string Rdp = "未连接", string SignIn = "—", bool CanOpenGroup = false, string UserName = "")
    {
        public string DeliveryText => Delivery switch
        {
            AgentDelivery.Connected => "代理在线",
            AgentDelivery.Disconnected => "投送已断开",
            AgentDelivery.NotDelivered => "代理未投送",
            AgentDelivery.Local => "本机直控",
            _ => "正在检测代理"
        };
        public string SessionDisplay => Session == "已登录" ? Rdp : Session;
        public string SessionDescription => Delivery == AgentDelivery.Local ? "Windows 主会话 · 本机直控"
            : $"Windows 会话{Session} · {DeliveryText} · 画面 {Rdp}";
        public string Nickname => Caption.Equals(UserName, StringComparison.OrdinalIgnoreCase) ? "" : Caption;
        public string AccountLabel => Nickname.Length == 0 ? UserName : $"{UserName} · {Nickname}";
        public string AccessibleName => $"{AccountLabel}，{SessionDescription}，BetterGI {Bgi}，当前配置组 {Group}，"
            + $"米游社签到 {SignIn}，今日 A/B 线 {Ending}，狗粮经验汇总 {DogfoodExp}，狗粮摩拉汇总 {DogfoodMora}，今日原石 {Primogems}，今日摩拉总收益 {MoraIncome}";
        public string DogfoodTotals => DogfoodExp == "—" && DogfoodMora == "—" ? "—" : $"{DogfoodExp} / {DogfoodMora}";
        public string MoraAccessibleName => $"{Caption}，今日摩拉总收益 {MoraIncome}，聚焦查看收益构成与明细";
    }

    private sealed class AccountRow(string id) : INotifyPropertyChanged
    {
        public string Id { get; } = id;
        public AccountSummary Summary { get; private set; } = new("", "检测中", AgentDelivery.Checking, "—", false, "—");
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(AccountSummary summary)
        {
            if (Summary == summary) return;
            Summary = summary;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
        }
    }

    private sealed record QuickAction(ActionItem Model, string Name, string Icon, string Detail)
    {
        public string AccessibleName => Detail.Length > 0 ? $"执行快捷动作，{Name}，{Detail}" : $"执行快捷动作，{Name}";
    }

    private sealed record QuickActionGroup(string Owner, string OwnerCaption, QuickAction[] Actions);

    private readonly record struct LogTailKey(string? AccountId, string? File, long Seq, int LineCount, bool? Bound, string? Error,
        BgiLogLevel Levels);

    private readonly DesktopPageRefresh _refresh = new("Overview");
    private bool _refreshAll, _resumeLogRead;
    private DispatcherOperation? _logScroll;
    private string? _selectedAccountId;
    private LogTailKey? _renderedLog;
    private int _logRefreshQueued;
    private bool _syncingAccounts;
    private GridLength _visibleLogHeight = new(1, GridUnitType.Star);
    private bool _logHidden;
    private bool _ready;

    public OverviewPage()
    {
        InitializeComponent();
        var state = ConfigStore.LoadState();
        RestoreLogLevels(state);
        RestoreSplitterPosition(LogRow, AccountsRow, state.OverviewLogHeightFraction);
        InitializeAccountColumns(state.OverviewAccountColumnWeights);
        _ready = true;
        Unloaded += (_, _) => OnPageDeactivated();
    }

    internal void OnPageActivated()
    {
        SetDisplay(DesktopPageRefresh.For(Window.GetWindow(this)), entered: true);
    }

    internal void SetDisplay(DesktopDisplay display, bool entered = false)
    {
        bool wasVisible = _refresh.Visible;
        bool catchUp = _refresh.Update(display, RefreshTick);
        if (!_refresh.Visible)
        {
            if (wasVisible) SuspendDisplay();
            return;
        }
        if (!wasVisible)
        {
            OverviewTrustEntries.SetActive(true);
            BgiLogCenter.Changed += OnLogsChanged;
            MiyousheService.LedgerRefreshed += OnMoraLedgerRefreshed;
        }
        if (!catchUp && !entered) return;
        _refreshAll = false;
        RefreshOverview(forceMora: catchUp);
        if (_resumeLogRead && _historySelection != null && _logRead == null)
            StartHistoryLogRead(_historySelection, retainOffset: true);
        _resumeLogRead = false;
        if (_logScroll == null) QueueLogPosition(LogText.VerticalOffset);
    }

    private void RefreshTick()
    {
        if (!IsVisible) return;
        if (!_refresh.Focused || _refreshAll) RefreshOverview();
        else
        {
            RefreshAccountPictures();
            RefreshFlows(App.Config);
        }
        _refreshAll = !_refreshAll;
    }

    internal void OnPageDeactivated()
    {
        SetDisplay(DesktopDisplay.Hidden);
        _resumeLogRead = false;
        ClearLogSelection();
    }

    private void SuspendDisplay()
    {
        ClearRefreshNotice();
        OverviewTrustEntries.SetActive(false);
        BgiLogCenter.Changed -= OnLogsChanged;
        MiyousheService.LedgerRefreshed -= OnMoraLedgerRefreshed;
        CloseMoraComposition(restoreFocus: false);
        _logScroll?.Abort();
        _logScroll = null;
        _resumeLogRead = _logRead != null;
        StopRunHistory();
    }

    private void RefreshAccountPictures()
    {
        if (AccountsList.ItemsSource is not AccountRow[] rows) return;
        foreach (var row in rows)
        {
            if (row.Summary.Delivery == AgentDelivery.Local) continue;
            string picture = RdpViewStatus.Get(row.Id).DesktopLabel;
            if (row.Summary.Rdp != picture)
                row.Update(row.Summary with { Rdp = picture });
        }
    }

    private void OnLogsChanged()
    {
        int generation = _refresh.Generation;
        if (!_refresh.Focused || Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _logRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _logRefreshQueued, 0);
            if (_refresh.Focused && generation == _refresh.Generation && IsVisible) RefreshLiveLog();
        }));
    }

    private static Account[] GetOverviewAccounts(AppConfig config)
        => AccountScope.Accounts(config)
            .Select((account, index) => (Account: account, Index: index))
            .OrderBy(entry => entry.Account.SortOrder <= 0 ? entry.Index + 1 : entry.Account.SortOrder)
            .Select(entry => entry.Account)
            .ToArray();

    private void RefreshOverview(bool forceMora = false)
    {
        var config = App.Config;
        var accounts = GetOverviewAccounts(config);
        var now = DateTime.Now;
        var gameDay = DogfoodRecordReader.CurrentBusinessDay(now);
        UpdateAccountRows(accounts, gameDay);
        _ = RefreshMoraTotalsAsync(forceMora);
        var selected = accounts.FirstOrDefault(account => account.Id == _selectedAccountId);

        RefreshQuickActions(config, selected);
        RefreshFlows(config);
        RefreshOverviewHistory(accounts, force: forceMora);
    }

    internal void RefreshQuickActions()
    {
        if (_refresh.Visible) RefreshQuickActions(App.Config, FindSelectedAccount());
    }

    private void RefreshQuickActions(AppConfig config, Account? selected)
    {
        var owners = GetActionOwners(config);
        var actions = config.Actions.Where(action => action != null && VisibleQuickAction(action, selected, owners, config))
            .Select(action =>
            {
                var matches = owners.Where(owner => ActionEditorWindow.TargetsOwner(action, owner, config)).ToArray();
                bool batch = QuickActionPlan.IsBatch(action);
                var target = batch ? null : selected ?? (matches.Length == 1 ? matches[0] : null);
                string owner = target == null ? "多会话" : target.Id == QuickActionPlan.PrimaryId ? "主账号" : AccountShortName(target);
                string ownerCaption = target == null ? "多会话" : DescribeAccount(target);
                var label = action.Name;
                string detail = "";
                if (batch)
                {
                    string? primary = QuickActionPlan.ConfiguredPrimaryAccount(config)?.Id;
                    int targetCount = QuickActionPlan.Targets(action)
                        .Select(id => id == QuickActionPlan.PrimaryId ? primary ?? id : id).Distinct().Count();
                    detail = $"{targetCount} 个目标 · {action.Steps.Count} 项任务";
                }
                if (!batch && matches.Length == 1 && !string.IsNullOrWhiteSpace(matches[0].UserName) &&
                    label.StartsWith(matches[0].UserName + " ", StringComparison.OrdinalIgnoreCase) &&
                    label.Length > matches[0].UserName.Length + 1)
                    label = label[(matches[0].UserName.Length + 1)..];
                return (Owner: owner, OwnerCaption: ownerCaption, Action: new QuickAction(action, label, action.Kind switch
                {
                    ActionKind.Close => "\uE71A",
                    ActionKind.Restart => "\uE72C",
                    _ => "\uE768"
                }, detail));
            }).ToArray();
        var groups = actions.GroupBy(row => (row.Owner, row.OwnerCaption))
            .Select(group => new QuickActionGroup(group.Key.Owner, group.Key.OwnerCaption,
                group.Select(row => row.Action).ToArray())).ToArray();
        if (QuickActionsList.ItemsSource is not QuickActionGroup[] previous || previous.Length != groups.Length ||
            previous.Where((group, index) => group.Owner != groups[index].Owner ||
                group.OwnerCaption != groups[index].OwnerCaption || !group.Actions.SequenceEqual(groups[index].Actions)).Any())
            QuickActionsList.ItemsSource = groups;
        NoActions.Text = "暂无快捷动作";
        NoActions.Visibility = actions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NewActionButton.IsEnabled = true;
        ManageActionsButton.IsEnabled = true;
    }

    private static bool VisibleQuickAction(ActionItem action, Account? selected, Account[] owners, AppConfig config)
        => selected == null ? owners.Any(owner => ActionEditorWindow.TargetsOwner(action, owner, config))
            : ActionEditorWindow.TargetsOwner(action, selected, config);

    private static Account[] GetActionOwners(AppConfig config)
    {
        var owners = GetFlowOwners(config).Where(account => AccountScope.IsAllowed(account, config));
        if (QuickActionPlan.ConfiguredPrimaryAccount(config) == null)
            owners = owners.Prepend(ActionEditorWindow.PrimaryAccount);
        return owners.DistinctBy(account => account.Id).ToArray();
    }

    private void UpdateAccountRows(Account[] accounts, DateTime gameDay)
    {
        // Keep containers and keyboard focus when only live status changes.
        var previous = AccountsList.ItemsSource as AccountRow[];
        var rows = previous != null && previous.Select(row => row.Id).SequenceEqual(accounts.Select(account => account.Id))
            ? previous : accounts.Select(account => new AccountRow(account.Id)).ToArray();
        var primary = QuickActionPlan.ConfiguredPrimaryAccount(App.Config);
        for (int index = 0; index < accounts.Length; index++)
        {
            var account = accounts[index];
            var state = AccountStateCenter.Get(account.Id);
            if (IsVisible) BgiRuntimeStatus.RefreshVisible(state);
            var dogfood = AccountOverviewData.ReadDogfood(state, gameDay);
            var diary = _moraTotalsDay == gameDay ? _moraCompositions.GetValueOrDefault(MoraAccount(account)) : null;
            var mora = diary?.Total;
            rows[index].Update(SummarizeAccount(account, state, primary == account) with
            {
                Ending = dogfood.RouteLabel,
                DogfoodExp = dogfood.Exp?.ToString("N0") ?? "—",
                DogfoodMora = dogfood.Mora?.ToString("N0") ?? "—",
                MoraIncome = mora == null ? "暂无数据" : mora.Amount.ToString("N0") + (mora.IsPartial ? "（部分）" : ""),
                Primogems = diary?.Primogems?.ToString("N0") ?? "暂无数据",
                SignIn = SignInText(account)
            });
        }

        var chosen = rows.FirstOrDefault(row => row.Id == _selectedAccountId);
        _selectedAccountId = chosen?.Id;
        _syncingAccounts = true;
        try
        {
            if (!ReferenceEquals(previous, rows)) AccountsList.ItemsSource = rows;
            if (AccountsList.SelectedItem != chosen) AccountsList.SelectedItem = chosen;
        }
        finally { _syncingAccounts = false; }

        NoAccounts.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }


    private AccountSummary SummarizeAccount(Account account, AccountState? state, bool primary)
    {
        bool running = state?.BgiRunning == true;
        string session = primary ? "主会话" : state == null ? "检测中"
            : !state.HasSession ? "未登录"
            : state.SessionState.Equals("Disc", StringComparison.OrdinalIgnoreCase) ||
                state.SessionState.Equals("Disconnected", StringComparison.OrdinalIgnoreCase) ? "已断开" : "已登录";
        AgentDelivery delivery = primary ? AgentDelivery.Local : state == null ? AgentDelivery.Checking
            : RelayClient.FindLiveForAccount(account, state.SessionId, out bool delivered) != null ? AgentDelivery.Connected
            : delivered ? AgentDelivery.Disconnected : AgentDelivery.NotDelivered;
        var runtime = BgiRuntimeStatus.ForDisplay(state);
        var currentGroup = BgiLogCenter.CurrentGroupForDisplay(state);
        bool historical = (OverviewDay.SelectedDate ?? DateTime.Today).Date < DateTime.Today;
        var latest = historical ? _overviewRuns.FirstOrDefault(row => row.AccountId == account.Id) : null;
        string group = historical ? latest?.Group ?? "—" : currentGroup?.Name
            ?? (runtime is { IsOneDragon: true, ExecutionName.Length: > 0 } ? "一条龙 " + runtime.ExecutionName : "—");
        string bgi = runtime switch
        {
            { Running: false } => "空闲",
            { ExecutionStopRequested: true } => "正在停止",
            { TaskPaused: true } => "任务已暂停",
            { Running: true } => "执行中",
            _ => running ? "运行中" : state?.HasSession == true ? "未运行" : "—",
        };
        return new(account.Caption, session, delivery, bgi, running, group, Rdp: primary ? "本机桌面" : RdpViewStatus.Get(account.Id).DesktopLabel,
            CanOpenGroup: historical ? latest != null : currentGroup.HasValue, UserName: AccountShortName(account));
    }



    private static string AccountShortName(Account account)
        => string.IsNullOrWhiteSpace(account.UserName) ? account.Caption : SessionService.BareName(account.UserName);

    private static string DescribeAccount(Account account)
        => account.Caption == account.UserName ? account.Caption : $"{account.Caption} · {account.UserName}";

    private static void ShowRows<T>(ItemsControl control, T[] rows)
    {
        if (control.ItemsSource is T[] previous && previous.SequenceEqual(rows)) return;
        control.ItemsSource = rows;
    }

    private void RefreshLog(Account account, AccountState? state, BgiLogCenter.GroupLogTail? tail)
    {
        var log = tail?.Snapshot;
        var key = new LogTailKey(account.Id, log?.LogFile, log?.LastSeq ?? 0, log?.Tail.Count ?? 0,
            log?.Bound ?? state?.Bound, log?.Error, _logLevels);
        var previous = _renderedLog;
        if (previous == key) return;
        _renderedLog = key;

        bool sameFile = previous?.AccountId == key.AccountId && previous?.File == key.File;
        double rawOffset = sameFile ? LogText.VerticalOffset : 0;
        double eventOffset = sameFile ? StructuredLogScroll()?.VerticalOffset ?? 0 : 0;
        string message = !string.IsNullOrWhiteSpace(log?.Error) ? "读取 BetterGI 日志失败：" + log.Error
            : key.Bound == false ? "尚未绑定 BetterGI 路径。可在设置中绑定后查看日志。"
            : key.Bound == true ? "等待 BetterGI 写入运行日志。" : "正在检查 BetterGI 日志。";
        var visible = tail?.Lines.Select(line => (Line: line, Level: BgiLogParser.ClassifyLevel(line.DisplayLevel)))
            .Where(item => (_logLevels & item.Level) != 0).ToArray() ?? [];
        var entries = visible.Select(item => FromLogLevel(new DateTimeOffset(item.Line.At).ToUnixTimeMilliseconds(),
            item.Level, item.Line.Text)).ToArray();
        if (tail?.Lines.Count > 0 && visible.Length == 0) message = NoMatchingLogLevels;
        var selected = StructuredLogList.SelectedItem as OverviewLogEvent;
        SetStructuredLog(entries, entries.Length == 0 ? message : "");
        if (selected != null) StructuredLogList.SelectedItem = entries.FirstOrDefault(item => item == selected);
        var raw = new System.Text.StringBuilder();
        _liveRawRanges = new (int, int)[entries.Length];
        int index = 0;
        foreach (var (line, _) in visible)
        {
            if (index != 0) raw.AppendLine();
            var original = line.Original ?? $"{line.At:HH:mm:ss}    {line.Text}";
            _liveRawRanges[index++] = (raw.Length, original.Length);
            raw.Append(original);
        }
        LogText.Text = entries.Length == 0 ? message : raw.ToString();
        QueueLogPosition(rawOffset, eventOffset);
    }

    private ScrollViewer? StructuredLogScroll() => StructuredLogList.FindChildren<ScrollViewer>().FirstOrDefault();

    private void QueueLogPosition(double rawOffset, double? eventOffset = null)
    {
        _logScroll?.Abort();
        _logScroll = null;
        if (!_refresh.Visible || _logHidden || _liveLogAccountId == null) return;
        var offset = eventOffset ?? StructuredLogScroll()?.VerticalOffset ?? 0;
        _logScroll = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _logScroll = null;
            if (_logHidden || !IsVisible || _liveLogAccountId == null) return;
            if (FollowLog.IsChecked == true)
            {
                LogText.ScrollToEnd();
                StructuredLogScroll()?.ScrollToEnd();
            }
            else
            {
                LogText.ScrollToVerticalOffset(rawOffset);
                StructuredLogScroll()?.ScrollToVerticalOffset(offset);
            }
        }));
    }

    private MainWindow? Host => Window.GetWindow(this) as MainWindow;

    private Account? FindSelectedAccount()
        => App.Config.Accounts.FirstOrDefault(account => account != null && account.Id == _selectedAccountId && AccountScope.IsAllowed(account));

    private void AccountsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingAccounts || e.Source != AccountsList || AccountsList.SelectedItem is not AccountRow row) return;
        SetOverviewScope(row.Id);
    }

    private void AccountsList_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is Button or Label { Name: "MoraCompositionAnchor" }) return;
        if (e.Key != Key.Enter || e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(AccountsList, source) is not ListBoxItem item) return;
        item.IsSelected = true;
        e.Handled = true;
    }


    private void ManageAccounts_Click(object sender, RoutedEventArgs e) => Host?.NavigateTo("console");


    private void ManageActions_Click(object sender, RoutedEventArgs e)
    {
        if (FindSelectedAccount() is { } account) Host?.NavigateToAccountActions(account.Id);
        else Host?.NavigateTo("launch");
    }

    private void QuickActionMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: Button { Tag: ActionItem action } placement } menu) return;
        var config = App.Config;
        string? id = (LaunchPage.ResolveQuickActionOwner(action, _selectedAccountId, config) ??
            GetActionOwners(config).Select(owner => LaunchPage.ResolveQuickActionOwner(action, owner.Id, config))
                .FirstOrDefault(owner => owner != null))?.Id;

        Account? ResolveOwner(AppConfig current) => LaunchPage.ResolveQuickActionOwner(action, id, current);
        void RefreshLists()
        {
            RefreshQuickActions();
            Host?.ReloadManagedQuickActions();
        }

        WorkbenchCopyMenu.PopulateAction(menu, placement, action, RefreshLists, () => ResolveOwner(App.Config) != null,
            () => LaunchPage.EditQuickAction(Window.GetWindow(this), action, ResolveOwner, _ => RefreshLists()),
            () => LaunchPage.DeleteQuickAction(Window.GetWindow(this), action, ResolveOwner, RefreshLists));
    }

    private void NewAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        ShowOwnerMenu(button, GetActionOwners(App.Config), App.Config, owner =>
        {
            Host?.CreateOverviewAction(owner);
            RefreshOverview();
        });
    }

    private async void RunAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ActionItem action } button || Host is not { } host) return;
        if (!VisibleQuickAction(action, FindSelectedAccount(), GetActionOwners(App.Config), App.Config)
            || !App.Config.Actions.Contains(action)) return;
        button.IsEnabled = false;
        try
        {
            var result = await host.RunOverviewActionAsync(action);
            if (!result.Ok) ThemedMessage.Info(host, "执行失败", result.Message);
            else if (_refresh.Visible && IsVisible)
            {
                if (FollowLog.IsChecked == true && _historyDay == DateTime.Today)
                    _manualHistorySelection = false;
                _nextHistoryRead = 0;
                if (_historyRead != null) _historyChangedDuringRead = true;
                ShowRefreshNotice($"已下发 · {action.Name}");
            }
            if (IsVisible) RefreshOverview();
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void FollowLog_Checked(object sender, RoutedEventArgs e)
    {
        if (_ready) QueueLogPosition(LogText.VerticalOffset);
    }

    private void OverviewSection_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverviewMinimumHeight();

    private void UpdateOverviewMinimumHeight()
    {
        if (!IsLoaded) return;
        OverviewLayout.MinHeight = Math.Max(500, OverviewTopRow.ActualHeight + OverviewExtras.ActualHeight +
            OverviewAccountCard.ActualHeight + OverviewAccountCard.Margin.Bottom + AccountsRow.MinHeight +
            (_logHidden ? 50 : LogRow.MinHeight) + 10 + 4);
    }

    private static void RestoreSplitterPosition(RowDefinition row, RowDefinition otherRow, double? fraction)
    {
        if (fraction is not (> 0 and < 1)) return;
        row.Height = new GridLength(fraction.Value, GridUnitType.Star);
        otherRow.Height = new GridLength(1 - fraction.Value, GridUnitType.Star);
    }

    private void Splitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled) SaveSplitterPosition(sender);
    }

    private void Splitter_KeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down) SaveSplitterPosition(sender);
    }

    private void SaveSplitterPosition(object splitter)
    {
        if (splitter != LogSplitter) return;
        var row = LogRow;
        var otherRow = AccountsRow;
        if (!row.Height.IsStar || !otherRow.Height.IsStar) return;
        double fraction = row.Height.Value / (row.Height.Value + otherRow.Height.Value);
        if (fraction is not (> 0 and < 1)) return;

        var state = ConfigStore.LoadState();
        if (state.OverviewLogHeightFraction == fraction) return;
        state.OverviewLogHeightFraction = fraction;
        ConfigStore.SaveState(state);
    }

    private void HideLog_Click(object sender, RoutedEventArgs e)
    {
        if (!_logHidden) _visibleLogHeight = LogRow.Height;
        _logHidden = !_logHidden;
        LogContent.Visibility = LogSplitter.Visibility = _logHidden ? Visibility.Collapsed : Visibility.Visible;
        LogRow.MinHeight = _logHidden ? 0 : 185;
        LogRow.Height = _logHidden ? GridLength.Auto : _visibleLogHeight;
        HideLogButton.Content = _logHidden ? "显示" : "隐藏";
        UpdateOverviewMinimumHeight();
        if (!_logHidden)
        {
            RenderOverviewHistory(GetOverviewAccounts(App.Config));
            QueueLogPosition(LogText.VerticalOffset);
        }
    }

}
