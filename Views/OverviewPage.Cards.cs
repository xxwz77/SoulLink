using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private sealed record CardInfo(int Variant, string Status, string Task, string Duration, bool Complete)
    {
        public bool Running => Status == "执行中";
        public bool Warning => Status is "需处理" or "失败" or "已中断" or "已断开" or "任务已暂停";
        public string AltText => string.IsNullOrEmpty(Duration) ? $"{Status}，{Task}" : $"{Status}，{Task}，{Duration}";
        public string Waiting => Status switch
        {
            "执行中" => "等待任务进度",
            "任务已暂停" => "任务已暂停",
            "空闲" or "未运行" or "运行中" => "等待下一次任务",
            _ => Status
        };
    }

    private bool _useCards;
    private bool _cardsVisible;
    private ItemsPanelTemplate? _listPanel;
    private Style? _tileStyle;

    private Style CreateTileStyle()
    {
        // A shared menu must resolve the current container again on every right-click and Shift+F10.
        var menu = new ContextMenu();
        menu.SetBinding(DataContextProperty, new Binding("PlacementTarget.DataContext") { Source = menu });
        var log = new MenuItem { Header = "查看运行日志" };
        var remote = new MenuItem { Header = "打开远控画面" };
        log.Click += CardLog_Click;
        remote.Click += CardRemote_Click;
        menu.Items.Add(log);
        menu.Items.Add(remote);
        remote.SetBinding(VisibilityProperty, new Binding("Summary.RemoteVisibility"));
        var style = new Style(typeof(ListBoxItem), (Style)FindResource("AccountTileContainer"));
        style.Setters.Add(new Setter(ContextMenuProperty, menu));
        return style;
    }
    private const double CardPitch = 234;
    private int _cardColumns = 1;

    private void RestoreAccountView(bool useCards)
    {
        _listPanel = AccountsList.ItemsPanel;
        _useCards = useCards;
        (useCards ? CardModeButton : ListModeButton).IsChecked = true;
    }

    private void AccountView_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton { IsChecked: true } radio) return;
        bool useCards = radio == CardModeButton;
        if (useCards == _useCards) return;
        _useCards = useCards;
        CloseMoraComposition(restoreFocus: false);
        ApplyAccountView();
        RefreshOverview();
        var state = ConfigStore.LoadState();
        state.OverviewAccountCards = useCards;
        ConfigStore.SaveState(state);
    }

    private void ApplyAccountView()
    {
        bool income = IncomeMode.IsChecked == true;
        bool cards = _useCards && !income;
        AccountViewChoice.Visibility = income ? Visibility.Collapsed : Visibility.Visible;
        CardActionsManager.Visibility = cards ? Visibility.Visible : Visibility.Collapsed;
        AccountTableHeader.Visibility = DensityButton.Visibility = cards ? Visibility.Collapsed : Visibility.Visible;
        MonitorColumns.Visibility = income || cards ? Visibility.Collapsed : Visibility.Visible;
        AccountsList.Resources["OverviewShortcutMin"] = cards ? 76d : 142d;
        AccountsList.Resources["OverviewShortcutMax"] = cards ? 123d : 240d;
        AccountsList.Resources["OverviewShortcutWidth"] = double.NaN;
        var selected = AccountsList.SelectedItem;
        _syncingAccounts = true;
        try
        {
            if (_cardsVisible != cards)
            {
                _cardsVisible = cards;
                AccountsList.ItemsPanel = cards ? (ItemsPanelTemplate)AccountsList.FindResource("AccountTiles") : _listPanel!;
                ScrollViewer.SetCanContentScroll(AccountsList, !cards);
                AccountsList.ItemContainerStyle = cards
                    ? _tileStyle ??= CreateTileStyle()
                    : (Style)FindResource("OverviewAccountRow");
                AccountsList.Padding = cards ? new Thickness(6,0,6,0) : new Thickness(0);
                AccountsList.Resources["OverviewCardColumns"] = 1;
                AccountsRow.MaxHeight = double.PositiveInfinity;
            }
            AccountsList.ItemTemplate = (DataTemplate)AccountsList.FindResource(
                income ? "IncomeAccountRow" : cards ? "MonitorAccountCard" : "MonitorAccountRow");
        }
        finally { _syncingAccounts = false; }
        UpdateCardSize();
        UpdateAccountHeightLimit();
        if (selected != null)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (ReferenceEquals(AccountsList.SelectedItem, selected)) AccountsList.ScrollIntoView(selected);
            }));
    }

    private void UpdateCardSize()
    {
        if (!_cardsVisible)
        {
            if (AccountsRow.MinHeight != 205) { AccountsRow.MinHeight = 205; UpdateOverviewMinimumHeight(); }
            return;
        }
        // Keep a scrollbar gutter in the width threshold to avoid oscillation on resize.
        _cardColumns = AccountsList.ActualWidth >= 988 ? 2 : 1;
        if (!Equals(AccountsList.Resources["OverviewCardColumns"], _cardColumns))
            AccountsList.Resources["OverviewCardColumns"] = _cardColumns;
        int lines = (AccountsList.Items.Count + _cardColumns - 1) / _cardColumns;
        double min = lines == 0 ? 205 : 80 + Math.Min(2, lines) * CardPitch;
        if (AccountsRow.MinHeight != min)
        {
            AccountsRow.MinHeight = min;
            UpdateOverviewMinimumHeight();
        }
    }

    private CardInfo DescribeCard(AccountSummary summary, AccountState? state, int index,
        DesktopRunHistory.Entry? last, bool historical)
    {
        // Completion comes only from a finished data-centre run. Reaching the last route is still running.
        var current = historical ? null : BgiLogCenter.OverviewGroupLog(state);
        bool live = !historical && (current != null || summary.Executing ||
            summary.Bgi is "任务已暂停" or "正在停止" || summary.CanOpenGroup);
        bool completed = !live && last?.Run.State == "Finished" &&
            (historical || (summary.Online && !summary.NeedsAttention));
        string status = historical ? last?.Status ?? "无记录"
            : summary.NeedsAttention ? "需处理" : !summary.Online ? summary.Session
            : live ? summary.Bgi : completed ? "已完成"
            : last?.Run.State is "Failed" or "Interrupted" or "Stopped" or "Cancelled" or "Canceled" ? last.Status : "空闲";
        string task = live ? (summary.Group == "—" ? "BetterGI" : summary.Group) + summary.RouteDetail
            : historical || completed || status is "失败" or "已中断" or "已停止" or "已取消"
                ? last?.Group ?? "暂无记录" : "暂无任务";
        string time = "";
        if (live && current is { StartedAt: var started } && started != DateTime.MinValue && started <= DateTime.Now)
        {
            var delta = DateTime.Now - started;
            time = $"{(int)delta.TotalHours:00}:{delta.Minutes:00}:{delta.Seconds:00}";
        }
        else if (!live && last != null && last.Duration != "—" && task == last.Group) time = last.Duration;
        int variant = live ? index & 1 : completed ? 2 : 3;
        return new(variant, status, task, time, completed);
    }

    private void CardLog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountRow row } ||
            !GetOverviewAccounts(App.Config).Any(a => a.Id == row.Id)) return;
        SetOverviewScope(row.Id);
        if (_logHidden) HideLog_Click(sender, e);
        if (_historyDay == DateTime.Today && BgiLogCenter.OverviewGroupLog(AccountStateCenter.Get(row.Id)) is { } current)
            SelectLiveLog(row.Id, current);
        else if (_overviewRuns.FirstOrDefault(entry => entry.AccountId == row.Id) is { } last)
            SelectRunLog(last);
        _manualHistorySelection = _historySelection != null || _liveLogAccountId != null;
        RenderOverviewHistory(GetOverviewAccounts(App.Config));
        LogContent.BringIntoView();
    }

    private void CardRemote_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountRow row } || Host is not { } host) return;
        var account = GetOverviewAccounts(App.Config).FirstOrDefault(a => a.Id == row.Id);
        if (account == null || AccountScope.IsPrimaryUser(account)) return;
        host.NavigateTo("console");
        host.ConsoleView.OpenOverviewAccount(account);
    }
}

public partial class ConsolePage
{
    internal void OpenOverviewAccount(Account account)
    {
        RefreshRdpAccountProjection();
        var row = _rows.FirstOrDefault(r => ReferenceEquals(r.Account, account));
        if (row != null && AccountScope.IsAllowed(account) && !AccountScope.IsPrimaryUser(account))
            _ = OpenManualViewAsync(row);
    }
}
