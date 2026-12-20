using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class RemoteAdminPage
{
    private IDisposable? _sessionUpdates;
    private readonly Dictionary<(int, string), TextBlock> _sessionDetails = new();

    private void InitializeSections()
    {
        foreach (RadioButton tab in SectionTabs.Children) tab.Checked += ChangeSection;
        UserScroll.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            // Use the viewport frame so a scrollbar appearing cannot toggle the column layout.
            bool sideBySide = e.NewSize.Width >= 1060;
            DeliveryColumn.Width = sideBySide ? new GridLength(0.82, GridUnitType.Star) : new GridLength(0);
            Grid.SetColumn(AgentSection, sideBySide ? 1 : 0);
            Grid.SetRow(AgentSection, sideBySide ? 0 : 1);
            AgentSection.Margin = sideBySide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 12, 0, 0);
        };
        AutoSessions.Checked += (_, _) => UpdateSessionActivity();
        AutoSessions.Unchecked += (_, _) => UpdateSessionActivity();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) OnPageActivated();
            else OnPageDeactivated();
        };
    }

    private void ChangeSection(object sender, RoutedEventArgs args)
    {
        UsersSection.Visibility = sender == UsersTab ? Visibility.Visible : Visibility.Collapsed;
        OthersSection.Visibility = sender == UsersTab ? OtherUsersPanel.Visibility : Visibility.Collapsed;
        SessionsSection.Visibility = sender == SessionsTab ? Visibility.Visible : Visibility.Collapsed;
        ProfilesSection.Visibility = sender == ProfilesTab ? Visibility.Visible : Visibility.Collapsed;
        RdpPolicyEditor.Visibility = sender == PolicyTab ? Visibility.Visible : Visibility.Collapsed;
        UserScroll.Visibility = sender == PolicyTab ? Visibility.Collapsed : Visibility.Visible;
        OperationsPanel.Visibility = sender == LogsTab ? Visibility.Visible : Visibility.Collapsed;
        if (sender == PolicyTab) RdpPolicyEditor.IsExpanded = true;
        if (sender == LogsTab)
        {
            OperationsPanel.IsExpanded = true;
            ClearLogAlert();
            LogScroll.ScrollToEnd();
        }
        UserScroll.ScrollToTop();
        OnPageActivated();
    }

    private void ClearLogAlert()
    {
        LogsTab.ClearValue(ForegroundProperty);
        LogsTab.ToolTip = null;
    }

    private void OnPageActivated()
    {
        UpdateVisibleRows();
        UpdateSessionActivity();
    }

    private void OnPageDeactivated()
    {
        _sessionUpdates?.Dispose();
        _sessionUpdates = null;
    }

    private void UpdateSessionActivity()
    {
        if (!IsVisible || SessionsTab.IsChecked != true || AutoSessions.IsChecked != true) OnPageDeactivated();
        else _sessionUpdates ??= TickHub.Register("WindowsSessions", 3, RenderSessions);
    }

    private void UpdateVisibleRows()
    {
        if (!IsVisible) return;
        if (SessionsTab.IsChecked == true) RenderSessions(true);
        if (ProfilesTab.IsChecked == true)
        {
            RenderProfiles();
            RenderDelivery();
        }
    }

    private void ImportUsers_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main && sender is Button button) main.ImportAccounts(button);
    }

    private void GeneralSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.NavigateTo("rdp-settings");
    }

    private void RedeployAll_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main && main.ConsoleView.BtnRedeployAll.IsEnabled)
            main.ConsoleView.BtnRedeployAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private Border CreateRow(string user, string? caption, out StackPanel info, out WrapPanel actions)
    {
        string title = string.IsNullOrWhiteSpace(caption) ? user : caption;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var letters = new StringInfo(string.IsNullOrWhiteSpace(user) ? title : user);
        var initials = CardText(letters.LengthInTextElements == 0 ? "—" :
            letters.SubstringByTextElements(0, Math.Min(2, letters.LengthInTextElements)).ToUpperInvariant(),
            13, "DesktopAccent", FontWeights.Bold);
        initials.HorizontalAlignment = HorizontalAlignment.Center;
        initials.VerticalAlignment = VerticalAlignment.Center;
        var badge = new Border { Child = initials, Width = 33, Height = 33, CornerRadius = new CornerRadius(11),
            VerticalAlignment = VerticalAlignment.Center };
        badge.SetResourceReference(Border.BackgroundProperty, "DesktopSelection");
        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 128, Margin = new Thickness(11,0,10,0) };
        var label = CardText(title, 14, "TextPrimary", FontWeights.SemiBold);
        label.ToolTip = title;
        identity.Children.Add(label);
        if (!string.Equals(user, title, StringComparison.OrdinalIgnoreCase) && user.Length > 2) AddRowDetail(identity, user);
        var person = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        person.Children.Add(badge);
        person.Children.Add(identity);
        grid.Children.Add(person);
        info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 315, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        var row = new Border { Child = grid };
        row.SetResourceReference(StyleProperty, "AccountRow");
        return row;
    }

    private static TextBlock AddRowDetail(Panel info, string text)
    {
        var detail = CardText(text, 12, "TextSecondary");
        detail.Margin = new Thickness(0,3,0,0);
        detail.TextWrapping = TextWrapping.Wrap;
        detail.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = detail });
        info.Children.Add(detail);
        return detail;
    }

    private void AddOpenAction(Panel actions, IEnumerable<Account> accounts)
    {
        var targets = accounts.Where(a => AccountScope.IsAllowed(a) && !AccountScope.IsPrimaryUser(a)).ToArray();
        if (targets.Length == 0) return;
        var open = CardButton("打开画面", "打开远程画面");
        void Open(Account account)
        {
            if (Window.GetWindow(this) is MainWindow main) main.ConsoleView.OpenAccountPicture(account);
        }
        if (targets.Length == 1) open.Click += (_, _) => Open(targets[0]);
        else
        {
            var menu = new ContextMenu();
            foreach (var account in targets)
            {
                var item = new MenuItem { Header = $"{account.Caption} · {account.RdpHost}" };
                item.Click += (_, _) => Open(account);
                menu.Items.Add(item);
            }
            open.ContextMenu = menu;
            open.Click += (_, _) => OpenCardMenu(open);
        }
        actions.Children.Add(open);
    }

    private void RenderSessions() => RenderSessions(false);

    private void RenderSessions(bool rebuild)
    {
        if (!IsVisible || SessionsTab.IsChecked != true) return;
        var sessions = AccountScope.Sessions(SessionService.FilterUsers(AccountStateCenter.Sessions));
        SessionCount.Text = $"Windows 会话 · {sessions.Count:N0}";
        SessionTime.Text = AccountStateCenter.IsSnapshotCurrent
            ? $"最近刷新 {AccountStateCenter.LastRefresh:HH:mm:ss} · 断开画面后 Windows 会话继续运行。"
            : "当前会话快照尚未更新，请刷新。";
        // Keep focused controls and scroll position when only the idle time changes.
        rebuild |= !_sessionDetails.Keys.SequenceEqual(sessions.Select(s => (s.Id, s.UserName)));
        if (rebuild)
        {
            _sessionDetails.Clear();
            SessionRows.Children.Clear();
        }
        foreach (var session in sessions)
        {
            var key = (session.Id, session.UserName);
            if (!_sessionDetails.TryGetValue(key, out var details))
            {
                var matches = AccountScope.Accounts(App.Config).Where(a => AccountScope.UsesLocalDelivery(a) &&
                    IsLocalWindowsName(a.EffectiveRdpUserName, session.UserName)).ToArray();
                var row = CreateRow(session.UserName, matches.FirstOrDefault()?.Caption, out var info, out var actions);
                details = AddRowDetail(info, "");
                details.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                _sessionDetails.Add(key, details);
                AddOpenAction(actions, matches);
                SessionRows.Children.Add(row);
            }
            details.Text = $"{(session.IsConsoleSession ? "主会话" : session.Badge)} · 会话 ID {session.Id} · {session.SessionName}\n空闲 {session.IdleDisplay} · 登录 {session.LogonDisplay}";
        }
    }

    private void RenderProfiles()
    {
        ProfileRows.Children.Clear();
        foreach (var account in AccountScope.Accounts(App.Config).Where(a => !AccountScope.IsPrimaryUser(a)).OrderBy(a => a.SortOrder))
        {
            var row = CreateRow(account.UserName, account.Caption, out var info, out var actions);
            row.Padding = new Thickness(16, 11, 16, 11);
            string client = account.RdpBackend switch
            {
                RdpClientBackend.SoulLink => "SoulLink RDP",
                RdpClientBackend.FreeRdp => "FreeRDP",
                _ => "Windows RDP"
            };
            info.Children.Add(CardText($"{client} · {RdpViewStatus.Get(account.Id).DesktopLabel}", 13, "TextPrimary", FontWeights.SemiBold));
            string host = string.IsNullOrWhiteSpace(account.RdpHost) ? "自动探测" : account.RdpHost;
            AddRowDetail(info, $"{host}:{account.RdpPort} · {account.RdpWidth} × {account.RdpHeight}" +
                (App.Config.Settings.AutoConnectAccountIds?.Contains(account.Id) == true ? " · 自动连接" : ""));
            var edit = CardButton("配置", $"配置 {account.Caption}");
            edit.Click += (_, _) =>
            {
                if (Window.GetWindow(this) is MainWindow main && AccountScope.IsAllowed(account) && App.Config.Accounts.Contains(account))
                    main.OpenRdpUserSettings(account.Id);
            };
            actions.Children.Add(edit);
            AddOpenAction(actions, new[] { account });
            ProfileRows.Children.Add(row);
        }
        if (ProfileRows.Children.Count == 0) AddRowDetail(ProfileRows, "还没有保存的连接。").Margin = new Thickness(20,0,20,17);
    }

    private void RenderDelivery()
    {
        AgentRows.Children.Clear();
        foreach (var account in AccountScope.Accounts(App.Config).Where(AccountScope.UsesLocalDelivery).OrderBy(a => a.SortOrder))
        {
            var row = CreateRow(account.UserName, account.Caption, out var info, out var actions);
            row.Padding = new Thickness(16, 11, 16, 11);
            var state = AccountStateCenter.Get(account.Id);
            string channel = "未采集", session = "等待会话数据";
            if (state is { LocalRuntimeSource: true, LanLogSource: false } && IsLocalWindowsName(state.UserName, account.UserName))
            {
                session = state.HasSession ? $"会话 {state.SessionId} · {state.SessionState}" : "未登录";
                channel = !state.HasSession ? "暂无会话"
                    : RelayClient.FindLiveForAccount(account, state.SessionId, out bool delivered) != null
                        ? "已连接" : delivered ? "已投送 · 已断开" : "未投送";
            }
            info.Children.Add(CardText(channel, 13, "TextPrimary", FontWeights.SemiBold));
            AddRowDetail(info, session);
            AddOpenAction(actions, new[] { account });
            AgentRows.Children.Add(row);
        }
        if (AgentRows.Children.Count == 0) AddRowDetail(AgentRows, "没有可投送的本地账号。").Margin = new Thickness(20,0,20,17);
    }
}

public partial class ConsolePage
{
    internal void OpenAccountPicture(Account account)
    {
        if (!App.Config.Accounts.Contains(account) || !AccountScope.IsAllowed(account) || AccountScope.IsPrimaryUser(account)) return;
        MainWindowRef?.NavigateTo("console");
        RefreshRdpAccountProjection();
        var row = _rows.FirstOrDefault(candidate => ReferenceEquals(candidate.Account, account));
        if (row == null) return;
        if (_openedIds.Contains(account.Id) && row.Chip is { } chip)
            chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, chip));
        else _ = OpenManualViewAsync(row);
    }
}
