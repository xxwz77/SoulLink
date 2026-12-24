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
using SoulLink.Theme;

namespace SoulLink.Views;

public partial class OverviewPage : UserControl
{
    private enum AgentDelivery { Checking, NotDelivered, Connected, Disconnected, Local }

    private sealed record AccountSummary(string Caption, string Session, AgentDelivery Delivery, string Bgi, bool BgiRunning, string Group,
        string Ending = "—", string DogfoodExp = "—", string DogfoodMora = "—", string MoraIncome = "—",
        string Primogems = "—", string Rdp = "未连接", string SignIn = "—", bool CanOpenGroup = false, string UserName = "",
        bool Online = false, bool Executing = false, bool NeedsAttention = false, bool HasIncome = false,
        GroupProgress? Progress = null, bool Alternate = false, CardInfo? Card = null)
    {
        public string DeliveryText => Delivery switch
        {
            AgentDelivery.Connected => "代理在线",
            AgentDelivery.Disconnected => "投送已断开",
            AgentDelivery.NotDelivered => "代理未投送",
            AgentDelivery.Local => "本机直控",
            _ => "正在检测代理"
        };
        public Visibility RemoteVisibility => Delivery == AgentDelivery.Local ? Visibility.Collapsed : Visibility.Visible;
        public string SessionDisplay => Session == "已登录" ? Rdp : Session;
        public string SessionDescription => Delivery == AgentDelivery.Local ? "Windows 主会话 · 本机直控"
            : $"Windows 会话{Session} · {DeliveryText} · 画面 {Rdp}";
        public string Nickname => Caption.Equals(UserName, StringComparison.OrdinalIgnoreCase) ? "" : Caption;
        public string AccountLabel => Nickname.Length == 0 ? UserName : $"{UserName} · {Nickname}";
        public string RouteDetail => Progress is { Detail.Length: > 0 } p && p.Detail != Group ? "  " + p.Detail : "";
        public string GroupDescription => Progress is { } p ? $"{Group}{RouteDetail} · {p.Count}" : Group;
        public string MonitorName => $"{AccountLabel}，{SessionDescription}，BetterGI {Bgi}，当前配置组 {GroupDescription}";
        public string AccessibleName => MonitorName + "，"
            + $"米游社签到 {SignIn}，今日 A/B 线 {Ending}，狗粮经验汇总 {DogfoodExp}，狗粮摩拉汇总 {DogfoodMora}，今日原石 {Primogems}，今日摩拉总收益 {MoraIncome}";
        public string DogfoodTotals => DogfoodExp == "—" && DogfoodMora == "—" ? "—" : $"{DogfoodExp} / {DogfoodMora}";
        public string MoraAccessibleName => $"{Caption}，今日摩拉总收益 {MoraIncome}，聚焦查看收益构成与明细";
    }

    private sealed class AccountRow(string id) : INotifyPropertyChanged
    {
        public string Id { get; } = id;
        public AccountSummary Summary { get; private set; } = new("", "检测中", AgentDelivery.Checking, "—", false, "—");
        public RowShortcut[] Shortcuts { get; private set; } = [];
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetShortcuts(RowShortcut[] shortcuts)
        {
            if (Shortcuts.SequenceEqual(shortcuts)) return;
            Shortcuts = shortcuts;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Shortcuts)));
        }

        public void Update(AccountSummary summary)
        {
            if (Summary == summary) return;
            Summary = summary;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
        }
    }

    private sealed record RowShortcut(ActionItem Model, string OwnerId, string Name)
    {
        public string AccessibleName => $"执行快捷动作，{Name}";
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
        MoonArt.Float(MoonGreeting);
        SetResourceReference(MoonCardsProperty, "MoonCardsVisible");
        UpdateRowDensity();
        var state = ConfigStore.LoadState();
        RestoreLogLevels(state);
        RestoreAccountView(state.OverviewAccountCards);
        RestoreSplitterPosition(LogRow, AccountsRow, state.OverviewLogHeightFraction);
        InitializeAccountColumns(state.OverviewAccountColumnWeights);
        _ready = true;
        ApplyOverviewMode();
        Unloaded += (_, _) => OnPageDeactivated();
    }

    private void OverviewMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        ApplyOverviewMode();
        RefreshOverview();
    }

    private void ApplyOverviewMode()
    {
        CloseMoraComposition(restoreFocus: false);
        bool income = IncomeMode.IsChecked == true;
        LiveMetrics.Visibility = LiveFilters.Visibility = income ? Visibility.Collapsed : Visibility.Visible;
        IncomeMetrics.Visibility = IncomeFilters.Visibility = income ? Visibility.Visible : Visibility.Collapsed;
        OverviewFooter.Visibility = HideLogButton.Visibility = FollowLog.Visibility = LiveMetrics.Visibility;
        LogContent.Visibility = income || _logHidden ? Visibility.Collapsed : Visibility.Visible;
        if (_logHidden)
        {
            LogRow.MinHeight = income ? 190 : 0;
            LogRow.Height = income ? _visibleLogHeight : GridLength.Auto;
        }
        AccountSectionTitle.Text = income ? "账号收益" : "账号状态";
        AccountColumns.Visibility = income ? Visibility.Visible : Visibility.Collapsed;
        ApplyAccountView();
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
            RefreshFlowSummary();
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
        // Editors can complete after navigation or minimization. Activation reads a fresh snapshot.
        if (!_refresh.Visible) return;
        var config = App.Config;
        var accounts = GetOverviewAccounts(config);
        var now = DateTime.Now;
        var gameDay = DogfoodRecordReader.CurrentBusinessDay(now);
        UpdateAccountRows(accounts, gameDay);
        _ = RefreshMoraTotalsAsync(forceMora);
        var selected = accounts.FirstOrDefault(account => account.Id == _selectedAccountId);

        RefreshQuickActions(config, selected);
        RefreshFlows(config);
        RefreshFlowSummary();
        RefreshOverviewHistory(accounts, force: forceMora);
    }

    internal void RefreshQuickActions()
    {
        if (_refresh.Visible) RefreshQuickActions(App.Config, FindSelectedAccount());
    }

    private void RefreshQuickActions(AppConfig config, Account? selected)
    {
        var owners = GetActionOwners(config);
        // Reuse the allowed owner set. Batch actions stay in the full action list with their target count.
        if (MonitorMode.IsChecked == true && AccountsList.ItemsSource is AccountRow[] rows)
        {
            var primary = QuickActionPlan.ConfiguredPrimaryAccount(config);
            var byOwner = config.Actions.Where(item => item != null && !QuickActionPlan.IsBatch(item))
                .ToLookup(item => item.AccountId == QuickActionPlan.PrimaryId ? primary?.Id ?? item.AccountId : item.AccountId);
            foreach (var row in rows)
            {
                var owner = owners.FirstOrDefault(account => account.Id == row.Id);
                row.SetShortcuts(owner == null ? [] : byOwner[row.Id]
                    .Where(item => ActionEditorWindow.TargetsOwner(item, owner, config))
                    .Select(item => new RowShortcut(item, row.Id, item.Name)).ToArray());
            }
        }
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
        var batch = actions.Where(entry => QuickActionPlan.IsBatch(entry.Action.Model)).Select(entry => entry.Action).ToArray();
        ShowRows(BatchActions, batch);
        BatchBar.Visibility = batch.Length != 0 && MonitorMode.IsChecked == true && FilterAll.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
        ActionCount.Text = actions.Length == 0 ? "" : actions.Length.ToString();
        NoActions.Text = selected == null ? "暂无快捷动作" : "当前账号暂无快捷动作";
        NoActions.Visibility = actions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NewActionButton.IsEnabled = true;
        ManageActionsButton.IsEnabled = true;
    }

    private static bool VisibleQuickAction(ActionItem action, Account? selected, Account[] owners, AppConfig config)
        => selected == null ? owners.Any(owner => ActionEditorWindow.TargetsOwner(action, owner, config))
            : ActionEditorWindow.TargetsOwner(action, selected, config);

    internal static Account[] GetActionOwners(AppConfig config)
    {
        var owners = GetFlowOwners(config).Where(account => AccountScope.IsAllowed(account, config));
        if (QuickActionPlan.ConfiguredPrimaryAccount(config) == null)
            owners = owners.Prepend(ActionEditorWindow.PrimaryAccount);
        return owners.DistinctBy(account => account.Id).ToArray();
    }

    private void UpdateAccountRows(Account[] accounts, DateTime gameDay)
    {
        // Keep containers and keyboard focus when only live status changes.
        var previous = _accountSnapshot;
        var rows = previous.Select(row => row.Id).SequenceEqual(accounts.Select(account => account.Id))
            ? previous : accounts.Select(account => new AccountRow(account.Id)).ToArray();
        var primary = QuickActionPlan.ConfiguredPrimaryAccount(App.Config);
        var income = IncomeMode.IsChecked == true ? new IncomeTotals() : null;
        var focusedIncome = income != null && _selectedAccountId != null ? new IncomeTotals() : null;
        var selectedDay = (_followToday ? DateTime.Today : OverviewDay.SelectedDate ?? DateTime.Today).Date;
        bool historical = selectedDay < DateTime.Today;
        var latest = (_cardsVisible || historical) && _historyDay == selectedDay
            ? _overviewRuns.DistinctBy(run => run.AccountId).ToDictionary(run => run.AccountId) : null;
        for (int index = 0; index < accounts.Length; index++)
        {
            var account = accounts[index];
            var state = AccountStateCenter.Get(account.Id);
            if (IsVisible) BgiRuntimeStatus.RefreshVisible(state);
            var dogfood = AccountOverviewData.ReadDogfood(state, gameDay);
            var key = MoraAccount(account);
            var diary = _moraTotalsDay == gameDay ? _moraCompositions.GetValueOrDefault(key) : null;
            var mora = diary?.Total;
            income?.Add(key, diary, dogfood.Exp);
            if (account.Id == _selectedAccountId) focusedIncome?.Add(key, diary, dogfood.Exp);
            var last = latest?.GetValueOrDefault(account.Id);
            var summary = SummarizeAccount(account, state, primary == account, historical, last) with
            {
                Alternate = (index & 1) != 0,
                HasIncome = dogfood.Exp.HasValue || dogfood.Mora.HasValue || mora != null || diary?.Primogems != null,
                Ending = dogfood.RouteLabel,
                DogfoodExp = dogfood.Exp?.ToString("N0") ?? "—",
                DogfoodMora = dogfood.Mora?.ToString("N0") ?? "—",
                MoraIncome = mora == null ? "暂无数据" : mora.Amount.ToString("N0") + (mora.IsPartial ? "（部分）" : ""),
                Primogems = diary?.Primogems?.ToString("N0") ?? "暂无数据",
                SignIn = SignInText(account)
            };
            rows[index].Update(_cardsVisible ? summary with { Card = DescribeCard(summary, state, index, last, historical) } : summary);
        }

        _accountSnapshot = rows;
        if (HasAccountFilter()) rows = rows.Where(MatchesAccountFilter).ToArray();
        var chosen = rows.FirstOrDefault(row => row.Id == _selectedAccountId);
        if (chosen == null && _selectedAccountId != null) ClearLogSelection();
        _selectedAccountId = chosen?.Id;
        RefreshMetricValues(_accountSnapshot, chosen == null ? income : focusedIncome);
        _syncingAccounts = true;
        try
        {
            int previousCount = AccountsList.Items.Count;
            ShowRows(AccountsList, rows);
            if (previousCount != rows.Length) UpdateAccountHeightLimit();
            if (AccountsList.SelectedItem != chosen) AccountsList.SelectedItem = chosen;
        }
        finally { _syncingAccounts = false; }

        EmptyAccountsLabel.Text = accounts.Length == 0 ? "暂无已配置账号" : "没有符合筛选条件的账号";
        NoAccounts.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        AccountDataButton.Visibility = AllAccountsButton.Visibility = chosen == null ? Visibility.Collapsed : Visibility.Visible;
        AccountCount.Text = _accountSnapshot.Length.ToString();
        AccountScopeLabel.Text = chosen?.Summary.AccountLabel ?? "";
    }


    private AccountSummary SummarizeAccount(Account account, AccountState? state, bool primary, bool historical, DesktopRunHistory.Entry? latest)
    {
        bool running = state?.BgiRunning == true;
        bool disconnected = state?.HasSession == true && (state.SessionState.Equals("Disc", StringComparison.OrdinalIgnoreCase)
            || state.SessionState.Equals("Disconnected", StringComparison.OrdinalIgnoreCase));
        string session = primary ? "主会话" : state == null ? "检测中"
            : !state.HasSession ? "未登录"
            : disconnected ? "已断开" : "已登录";
        AgentDelivery delivery = primary ? AgentDelivery.Local : state == null ? AgentDelivery.Checking
            : RelayClient.FindLiveForAccount(account, state.SessionId, out bool delivered) != null ? AgentDelivery.Connected
            : delivered ? AgentDelivery.Disconnected : AgentDelivery.NotDelivered;
        var runtime = BgiRuntimeStatus.ForDisplay(state);
        var currentGroup = BgiLogCenter.CurrentGroupForDisplay(state);
        string group = historical ? latest?.Group ?? "—" : currentGroup?.Name
            ?? (runtime is { IsOneDragon: true, ExecutionName.Length: > 0 } ? "一条龙 " + runtime.ExecutionName : "—");
        // A confirmed current group remains visible while the runtime connection is being re-established.
        bool executing = runtime == null ? currentGroup.HasValue :
            runtime is { Running: true, TaskPaused: false, ExecutionStopRequested: not true };
        string bgi = runtime switch
        {
            { Running: false } => "空闲",
            { ExecutionStopRequested: true } => "正在停止",
            { TaskPaused: true } => "任务已暂停",
            _ when executing => "执行中",
            _ => running ? "运行中" : state?.HasSession == true ? "未运行" : "—",
        };
        bool online = primary || (state?.HasSession == true && !disconnected);
        return new(account.Caption, session, delivery, bgi, running, group,
            Online: online, Executing: executing,
            Progress: (MoonArt.Decorated || _cardsVisible) && !historical &&
                BgiLogCenter.OverviewProgressFor(state, runtime, currentGroup?.Name ?? "") is { } p
                    ? new GroupProgress(p.Current, p.Total, p.Detail) : null,
            NeedsAttention: !primary && (disconnected || (online && delivery is AgentDelivery.Disconnected or AgentDelivery.NotDelivered)),
            Rdp: primary ? "本机桌面" : RdpViewStatus.Get(account.Id).DesktopLabel,
            CanOpenGroup: historical ? latest != null : currentGroup.HasValue, UserName: AccountShortName(account));
    }



    private static string AccountShortName(Account account)
        => string.IsNullOrWhiteSpace(account.UserName) ? account.Caption : SessionService.BareName(account.UserName);

    internal static string DescribeAccount(Account account)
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


    private void AllAccounts_Click(object sender, RoutedEventArgs e) => SetOverviewScope(null);

    private void AccountData_Click(object sender, RoutedEventArgs e)
    {
        if (FindSelectedAccount() is { } account) Host?.NavigateToAccountData(account.Id);
    }

    private void ManageAccounts_Click(object sender, RoutedEventArgs e) => Host?.NavigateTo("console");


    private void ManageActions_Click(object sender, RoutedEventArgs e)
        => Host?.NavigateToAccountActions(FindSelectedAccount()?.Id);

    // Fit whole shortcut buttons in the card gutter. The list keeps its original variable widths.
    private void ShortcutViewport_Changed(object sender, ScrollChangedEventArgs e)
    {
        if (!_cardsVisible || sender is not ScrollViewer strip || e.OriginalSource != strip ||
            e.ViewportWidthChange == 0 || e.ViewportWidth <= 4) return;
        double slots = Math.Max(1, Math.Floor(e.ViewportWidth / 92));
        double width = Math.Floor(e.ViewportWidth / slots) - 4;
        strip.Resources["OverviewShortcutMin"] = 0d;
        strip.Resources["OverviewShortcutMax"] = double.PositiveInfinity;
        strip.Resources["OverviewShortcutWidth"] = width;
    }

    private void RowActions_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.Delta == 0) return;
        double delta = _cardsVisible && scroll.Resources["OverviewShortcutWidth"] is double width
            ? Math.Sign(e.Delta) * (width + 4) : e.Delta;
        double next = Math.Clamp(scroll.HorizontalOffset - delta, 0, scroll.ScrollableWidth);
        e.Handled = true;
        if (next != scroll.HorizontalOffset) scroll.ScrollToHorizontalOffset(next);
        else if (scroll.Parent is UIElement parent) parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            { RoutedEvent = Mouse.MouseWheelEvent });
    }

    private void RowActions_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ScrollViewer scroll || Keyboard.Modifiers != ModifierKeys.None ||
            e.Key is not (Key.Left or Key.Right or Key.Home or Key.End) ||
            Keyboard.FocusedElement is not Button { DataContext: RowShortcut } current) return;
        var buttons = scroll.FindChildren<Button>().Where(b => b.DataContext is RowShortcut && b.IsEnabled).ToList();
        int index = buttons.IndexOf(current);
        if (index < 0) return;
        int next = e.Key switch
        {
            Key.Home => 0,
            Key.End => buttons.Count - 1,
            Key.Left => Math.Max(0, index - 1),
            _ => Math.Min(buttons.Count - 1, index + 1)
        };
        buttons[next].Focus();
        buttons[next].BringIntoView();
        e.Handled = true;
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

    private void NewRowAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountRow row }) return;
        var account = GetActionOwners(App.Config).FirstOrDefault(owner => owner.Id == row.Id);
        if (account == null) return;
        Host?.CreateOverviewAction(account);
        RefreshOverview();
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
        if (button.DataContext is RowShortcut shortcut)
        {
            if (!ReferenceEquals(shortcut.Model, action) || QuickActionPlan.IsBatch(action) ||
                LaunchPage.ResolveQuickActionOwner(action, shortcut.OwnerId, App.Config) == null) return;
        }
        else if (!VisibleQuickAction(action, FindSelectedAccount(), GetActionOwners(App.Config), App.Config)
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
            if (_refresh.Visible && IsVisible) RefreshOverview();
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

    private void AccountContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged || (_cardsVisible && e.WidthChanged)) UpdateAccountHeightLimit();
    }

    private void UpdateAccountHeightLimit()
    {
        if (_cardsVisible)
        {
            UpdateCardSize();
            int lines = (AccountsList.Items.Count + _cardColumns - 1) / _cardColumns;
            AccountsRow.MaxHeight = Math.Max(AccountsRow.MinHeight, lines * CardPitch + 80);
            return;
        }
        // Keep the saved star ratio for long lists. Short lists only need room for
        // the measured rows (including action scrollbars), headers and batch bar.
        if (!LogRow.Height.IsStar || AccountsList.ActualHeight <= 0)
        {
            AccountsRow.MaxHeight = double.PositiveInfinity;
            return;
        }

        double height = OverviewAccountCard.ActualHeight - AccountsList.ActualHeight;
        for (int i = 0; i < AccountsList.Items.Count; i++)
        {
            if (AccountsList.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem item ||
                item.ActualHeight <= 0)
            {
                // Virtualized rows still need the full scrollable viewport.
                AccountsRow.MaxHeight = double.PositiveInfinity;
                return;
            }
            height += item.ActualHeight;
        }
        AccountsRow.MaxHeight = Math.Max(AccountsRow.MinHeight, Math.Ceiling(height) + 8);
    }

    private void OverviewSection_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverviewMinimumHeight();

    private void UpdateOverviewMinimumHeight()
    {
        if (!IsLoaded) return;
        OverviewLayout.MinHeight = Math.Max(500, OverviewTopRow.ActualHeight + OverviewExtras.ActualHeight +
            (OverviewFooter.Visibility == Visibility.Visible ? OverviewFooter.ActualHeight + OverviewFooter.Margin.Top : 0) +
            AccountsRow.MinHeight + LogRow.MinHeight + 14);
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
        LogRow.MinHeight = _logHidden ? 0 : 190;
        LogRow.Height = _logHidden ? GridLength.Auto : _visibleLogHeight;
        UpdateAccountHeightLimit();
        HideLogButton.Content = _logHidden ? "显示日志" : "隐藏日志";
        UpdateOverviewMinimumHeight();
        if (!_logHidden)
        {
            RenderOverviewHistory(GetOverviewAccounts(App.Config));
            QueueLogPosition(LogText.VerticalOffset);
        }
    }

}
