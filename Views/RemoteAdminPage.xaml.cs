using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    /// <summary>
    /// 账号与会话页：本机 Windows 账户 + RDP Wrapper（TermWrap）。
    ///
    /// 对应原来 bat 脚本的功能：
    ///   1 新增远程桌面用户 → 这里（新建用户，可自动入组、自动生成连接配置）
    ///   2 远程桌面端口开关 → 保留在用户与账号区（见端口开关）
    ///   3 家庭版加组策略   → 未实现（当前系统是专业版，本身就有组策略）
    ///   4 打开组策略编辑器 → 系统工具
    ///   5 sfc 系统修复     → 系统工具
    ///   6 显隐用户         → 这里（每行的显示/隐藏按钮）
    ///   7 删除用户         → 这里（危险操作，二次确认）
    /// 另加：密码永不过期、RDP Wrapper 管理
    /// </summary>
    public partial class RemoteAdminPage : UserControl
    {
        private sealed record WindowsSessionCard(LocalUserInfo User, Account Account, TextBlock Summary,
            TextBlock Session, TextBlock Delivery, TextBlock Group, TextBlock Pickups);

        private List<LocalUserInfo> _users = new();
        private bool _busy;
        private int _operationCount;

        public RemoteAdminPage()
        {
            InitializeComponent();
            // ★ 3.1.11：按钮被挡住时用户点了，就把原因写到提示行（并让提示行闪一下）。
            //   以前是 IsEnabled=false，点击被 WPF 直接吞掉，用户只看到"点了没反应"。
            BtnCreateUser.BlockedFeedback = ShowNewUserHint;
            NewHostText.Text = "连接地址：" + AccountProvisioner.NextLoopbackHost(App.Config.Accounts);
            ValidateNewUser();
        }

        /// <summary>把「为什么点不动」显示到提示行，并让这一行短暂高亮，避免用户漏看。</summary>
        private void ShowNewUserHint(string hint)
        {
            try
            {
                NewValidText.Text = hint;
                NewValidText.Foreground = UiBrush.Get("RoseBrush");
                if (ThemeManager.AnimationsDisabled) return;
                var fade = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(650))
                {
                    AutoReverse = true,
                    EasingFunction = new System.Windows.Media.Animation.QuadraticEase()
                };
                NewValidText.BeginAnimation(OpacityProperty, fade);
            }
            catch { }
        }


        // ── 日志 ─────────────────────────────────────────────────────────

        private void Log(string msg, bool isError = false, string? component = null)
        {
            try
            {
                var line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
                LogText.Text += (LogText.Text.Length == 0 ? "" : Environment.NewLine) + line;
                OperationsPanel.Header = $"操作日志 · {++_operationCount:N0} 条";
                if (isError) OperationsPanel.IsExpanded = true;
                LogScroll.ScrollToEnd();
                if (component != null)
                    ApplicationLog.Write(component, msg);
                else if (isError)
                    LogBus.Error("账号与会话", msg);
            }
            catch { }
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e)
        {
            LogText.Text = "";
            _operationCount = 0;
            OperationsPanel.Header = "操作日志";
        }

        private void BtnShowNewUser_Click(object sender, RoutedEventArgs e)
        {
            bool open = NewUserPanel.Visibility != Visibility.Visible;
            NewUserPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            BtnShowNewUser.Content = open ? "收起表单" : "添加用户";
            if (open) NewNickBox.Focus();
        }

        // ── 加载 ─────────────────────────────────────────────────────────

        public async Task ReloadAsync()
        {
            if (_busy) return;
            _busy = true;
            try
            {
                SubTitle.Text = "当前系统：" + DescribeWindowsVersion();

                if (!LocalUserService.IsElevated())
                    Log("警告：当前不是管理员权限，多数操作会失败", true);

                _users = await LocalUserService.ListAsync();
                var cards = RenderUsers();

                WrapDirBox.Text = string.IsNullOrWhiteSpace(WrapDirBox.Text)
                    ? RdpWrapService.ConfiguredWrapDir() ?? RdpWrapService.DefaultWrapDir
                    : WrapDirBox.Text;
                RefreshWrapStatus();
                await RefreshSessionDetailsAsync(cards);
            }
            catch (Exception ex)
            {
                Log("加载失败：" + ex.Message, true);
            }
            finally { _busy = false; }
        }

        private static string DescribeWindowsVersion()
        {
            int build = Environment.OSVersion.Version.Build;
            string buildNumber = build.ToString();
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                if (key == null) return $"Windows · 内部版本 {buildNumber}";

                string? productName = (key.GetValue("ProductName") as string)?.Trim();
                string? release = (key.GetValue("DisplayVersion") as string)?.Trim();
                bool isClient = string.Equals(key.GetValue("InstallationType") as string, "Client", StringComparison.OrdinalIgnoreCase);

                // Windows 11 still reports some client editions as Windows 10 in ProductName.
                if (isClient && build >= 22000)
                {
                    if (string.IsNullOrEmpty(productName)) productName = "Windows 11";
                    else if (productName.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase))
                        productName = "Windows 11" + productName["Windows 10".Length..];
                }
                if (string.IsNullOrWhiteSpace(release) && build < 19042)
                    release = (key.GetValue("ReleaseId") as string)?.Trim();
                if (key.GetValue("UBR") is int revision && revision >= 0)
                    buildNumber += "." + revision;

                string name = string.IsNullOrEmpty(productName) ? "Windows" : productName;
                string releaseLabel = string.IsNullOrEmpty(release) ? "" : " " + release;
                return $"{name}{releaseLabel} · 内部版本 {buildNumber}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return $"Windows · 内部版本 {buildNumber}";
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            try { await ReloadAsync(); Log("已刷新"); }
            catch (Exception ex) { Log("刷新失败：" + ex.Message, true); }
        }

        // ── 用户列表 ─────────────────────────────────────────────────────

        private WindowsSessionCard[] RenderUsers()
        {
            UserList.Children.Clear();
            OtherUserList.Children.Clear();
            bool hadOtherUsers = OtherUsersPanel.Visibility == Visibility.Visible;
            var profiles = AccountScope.Accounts(App.Config).Where(AccountScope.UsesLocalDelivery)
                .OrderBy(account => account.SortOrder).ToArray();
            var cards = new List<WindowsSessionCard>();

            foreach (var user in _users)
            {
                Account[] related = IsReadOnly(user) ? [] : profiles.Where(account => MatchesProfile(account, user)).ToArray();
                if (related.Length == 0)
                {
                    OtherUserList.Children.Add(BuildUserCard(user, related, cards));
                    continue;
                }
                UserList.Children.Add(BuildUserCard(user, related, cards));
            }

            OtherUsersPanel.Visibility = OtherUserList.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            OtherUsersPanel.Header = $"其他 Windows 账户 · {OtherUserList.Children.Count:N0} 个";
            if (!hadOtherUsers && OtherUserList.Children.Count > 0)
                OtherUsersPanel.IsExpanded = cards.Count == 0;
            NoUserHint.Visibility = _users.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            NoUserHint.Text = "没有读到本地用户。";
            UserSummary.Text = _users.Count == 0 ? "" : $"共 {_users.Count:N0} 个账户 · {_users.Count(user => user.IsRemoteUser):N0} 个可远程登录 · {_users.Count(user => user.Hidden):N0} 个已隐藏";
            return cards.ToArray();
        }

        private static bool IsKnownBuiltInName(string name)
        {
            string bare = SessionService.BareName(name);
            string[] names = { "Administrator", "Guest", "DefaultAccount", "WDAGUtilityAccount", "defaultuser0", "All Users", "Default" };
            return names.Any(candidate => string.Equals(candidate, bare, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsReadOnly(LocalUserInfo user) => user.IsBuiltIn || IsKnownBuiltInName(user.Name);

        private static bool IsLocalWindowsName(string name, string user)
        {
            string candidate = name.Trim();
            int slash = candidate.LastIndexOf('\\');
            if (slash >= 0)
            {
                string authority = candidate[..slash];
                if (authority != "." && !string.Equals(authority, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                    return false;
                candidate = candidate[(slash + 1)..];
            }
            return string.Equals(candidate, user, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesProfile(Account profile, LocalUserInfo user)
            => AccountScope.UsesLocalDelivery(profile) && IsLocalWindowsName(
                string.IsNullOrWhiteSpace(profile.RdpUserName) ? profile.UserName : profile.RdpUserName, user.Name);

        private UIElement BuildUserCard(LocalUserInfo user, Account[] profiles, List<WindowsSessionCard> cards)
        {
            var account = profiles.FirstOrDefault();
            var content = new StackPanel();
            var heading = new Grid();
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var userName = new StringInfo(user.Name);
            string initials = userName.LengthInTextElements == 0 ? "—"
                : userName.SubstringByTextElements(0, Math.Min(2, userName.LengthInTextElements)).ToUpperInvariant();
            var badgeText = CardText(initials, 12, "DesktopAccent", FontWeights.Bold);
            badgeText.HorizontalAlignment = HorizontalAlignment.Center;
            badgeText.VerticalAlignment = VerticalAlignment.Center;
            var badge = new Border { Child = badgeText, Width = 36, Height = 36, CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            badge.SetResourceReference(Border.BackgroundProperty, "DesktopSelection");
            heading.Children.Add(badge);

            var titleGroup = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            string title = account == null || string.IsNullOrWhiteSpace(account.Caption) ? user.Name : account.Caption;
            var name = CardText(title, 14, "TextPrimary", FontWeights.Bold);
            name.ToolTip = title;
            titleGroup.Children.Add(name);
            string? history = account == null ? null : IsLocalWindowsName(account.UserName, user.Name)
                ? "正在读取今日运行记录…" : "运行数据未关联";
            var summary = CardText(AccountSubtitle(user, title, history), 11, "TextSecondary");
            summary.Margin = new Thickness(0, 3, 0, 0);
            titleGroup.Children.Add(summary);
            var policy = CardText(WindowsAccountPolicy(user), 11, "TextSecondary");
            policy.Margin = new Thickness(0, 3, 0, 0);
            policy.ToolTip = policy.Text;
            titleGroup.Children.Add(policy);
            Grid.SetColumn(titleGroup, 1);
            heading.Children.Add(titleGroup);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            if (account != null)
            {
                var settings = CardButton("RDP 设置", "打开该账号的 RDP 设置");
                if (profiles.Length == 1)
                    settings.Click += (_, _) => OpenRdpSettings(user, account.Id);
                else
                {
                    var connections = new ContextMenu();
                    foreach (var profile in profiles)
                    {
                        var connection = new MenuItem { Header = $"{profile.Caption} · {profile.RdpHost}" };
                        connection.Click += (_, _) => OpenRdpSettings(user, profile.Id);
                        connections.Items.Add(connection);
                    }
                    settings.ContextMenu = connections;
                    settings.Click += (_, _) => OpenCardMenu(settings);
                }
                actions.Children.Add(settings);
            }
            if (!IsReadOnly(user))
                actions.Children.Add(BuildUserActions(user));
            Grid.SetColumn(actions, 2);
            heading.Children.Add(actions);
            content.Children.Add(heading);

            if (account != null)
            {
                var detail = new Grid();
                detail.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                detail.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                detail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                detail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var session = AddSessionField(detail, 0, 0, "Windows 会话");
                var delivery = AddSessionField(detail, 0, 1, "代理投送");
                var group = AddSessionField(detail, 1, 0, "配置组");
                var pickups = AddSessionField(detail, 1, 1, "拾取次数");
                var inner = new Border { Child = detail, CornerRadius = new CornerRadius(13),
                    Padding = new Thickness(14, 10, 14, 3), Margin = new Thickness(0, 11, 0, 0) };
                inner.SetResourceReference(Border.BackgroundProperty, "GlassFillStrong");
                content.Children.Add(inner);
                cards.Add(new WindowsSessionCard(user, account, summary, session, delivery, group, pickups));
            }

            var card = new Border { Child = content, Padding = new Thickness(0, 11, 0, 13), BorderThickness = new Thickness(0, 1, 0, 0) };
            card.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
            return card;
        }

        private static TextBlock CardText(string text, double size, string color, FontWeight? weight = null)
        {
            var result = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis };
            result.SetResourceReference(TextBlock.ForegroundProperty, color);
            return result;
        }

        private static TextBlock AddSessionField(Grid grid, int row, int column, string heading)
        {
            var field = new StackPanel { Margin = new Thickness(0, 0, column == 0 ? 12 : 0, 9) };
            field.Children.Add(CardText(heading, 11, "TextSecondary"));
            var value = CardText("未采集", 12, "TextPrimary", FontWeights.SemiBold);
            value.Margin = new Thickness(0, 3, 0, 0);
            field.Children.Add(value);
            Grid.SetRow(field, row);
            Grid.SetColumn(field, column);
            grid.Children.Add(field);
            return value;
        }

        private static string WindowsAccountPolicy(LocalUserInfo user)
            => string.Join(" · ", new[]
            {
                user.IsRemoteUser ? "可远程登录" : "未加入远程桌面用户组",
                user.IsAdmin ? "管理员" : "普通用户",
                user.PasswordNeverExpires ? "密码永不过期" : "密码会过期",
                user.Enabled ? "已启用" : "已禁用",
                user.Hidden ? "已隐藏" : "登录界面可见",
                IsReadOnly(user) ? "内置账户，仅供查看" : null
            }.Where(label => label != null));

        private static string AccountSubtitle(LocalUserInfo user, string title, string? run)
            => string.Join(" · ", new[] { !string.Equals(user.Name, title, StringComparison.OrdinalIgnoreCase) ? user.Name : null, run }
                .Where(part => !string.IsNullOrWhiteSpace(part)));

        private Button CardButton(string text, string name)
        {
            var button = new Button { Content = text, ToolTip = name, FontSize = 12,
                Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(5, 0, 0, 0) };
            button.SetResourceReference(StyleProperty, "DesktopButton");
            AutomationProperties.SetName(button, name);
            return button;
        }

        private Button BuildUserActions(LocalUserInfo user)
        {
            var menu = new ContextMenu();
            if (!string.Equals(user.Name, SessionService.BareName(SessionService.CurrentUser), StringComparison.OrdinalIgnoreCase))
                menu.Items.Add(UserAction(user.Hidden ? "显示" : "隐藏", () => ToggleHiddenAsync(user)));
            menu.Items.Add(UserAction("修改密码", () => ChangePasswordAsync(user)));
            menu.Items.Add(UserAction(user.PasswordNeverExpires ? "恢复过期" : "永不过期", () => ToggleExpireAsync(user)));
            menu.Items.Add(new Separator());
            menu.Items.Add(UserAction("删除账户", () => DeleteUserAsync(user), danger: true));

            var button = CardButton("⋯", $"{user.Name} 的账户操作");
            button.ContextMenu = menu;
            button.Click += (_, _) => OpenCardMenu(button);
            return button;
        }

        private MenuItem UserAction(string title, Func<Task> action, bool danger = false)
        {
            var item = new MenuItem { Header = title };
            if (danger) item.SetResourceReference(MenuItem.ForegroundProperty, "RoseBrush");
            item.Click += async (_, _) =>
            {
                try { item.IsEnabled = false; await action(); }
                catch (Exception ex) { Log("操作失败：" + ex.Message, true); }
                finally { item.IsEnabled = true; }
            };
            return item;
        }

        private static void OpenCardMenu(Button button)
        {
            var menu = button.ContextMenu;
            if (menu == null) return;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        private void OpenRdpSettings(LocalUserInfo user, string accountId)
        {
            if (IsReadOnly(user) || !AccountScope.Accounts(App.Config).Any(profile =>
                    profile.Id == accountId && MatchesProfile(profile, user))) return;
            if (Window.GetWindow(this) is MainWindow window) window.OpenRdpUserSettings(accountId);
        }

        private async Task RefreshSessionDetailsAsync(WindowsSessionCard[] cards)
        {
            var validCards = cards.Where(card => IsLocalWindowsName(card.Account.UserName, card.User.Name)).ToArray();
            if (validCards.Length == 0) return;
            try
            {
                var day = DateTime.Today;
                var readings = await Task.Run(() => validCards.Select(card =>
                {
                    var state = AccountStateCenter.Get(card.Account.Id);
                    if (state == null || state.LanLogSource || !state.LocalRuntimeSource ||
                        !IsLocalWindowsName(state.UserName, card.User.Name))
                        return (Card: card, Session: "未采集", Delivery: "未采集", Group: "", Pickups: (long?)null);

                    bool disconnected = string.Equals(state.SessionState, "Disc", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(state.SessionState, "Disconnected", StringComparison.OrdinalIgnoreCase);
                    string session = state.HasSession ? $"会话 {state.SessionId:N0} · {(disconnected ? "已断开" : "已登录")}" : "未登录";
                    string delivery = !state.HasSession ? "暂无会话"
                        : RelayClient.FindLiveForAccount(card.Account, state.SessionId, out bool delivered) != null
                            ? "已连接" : delivered ? "已投送 · 已断开" : "未投送";
                    var current = BgiLogCenter.CurrentGroupForDisplay(state);
                    long? pickups = state.Bound && state.Today.Day.Date == day ? state.Today.PickTotal : null;
                    return (Card: card, Session: session, Delivery: delivery, Group: current?.Name ?? "", Pickups: pickups);
                }).ToArray());

                foreach (var reading in readings)
                {
                    reading.Card.Session.Text = reading.Session;
                    reading.Card.Delivery.Text = reading.Delivery;
                    if (reading.Group.Length != 0) reading.Card.Group.Text = reading.Group;
                    if (reading.Pickups.HasValue) reading.Card.Pickups.Text = reading.Pickups.Value.ToString("N0");
                }

                var records = await DesktopRunHistory.ReadDayAsync(validCards.Select(card => card.Account).ToArray(), day);
                if (records == null)
                {
                    ShowSessionHistoryUnavailable(validCards);
                    return;
                }
                var byAccount = records.ToLookup(record => record.AccountId, StringComparer.OrdinalIgnoreCase);
                foreach (var reading in readings)
                {
                    var card = reading.Card;
                    var runs = byAccount[card.Account.Id].ToArray();
                    var latest = runs.FirstOrDefault();
                    string title = string.IsNullOrWhiteSpace(card.Account.Caption) ? card.User.Name : card.Account.Caption;
                    card.Summary.Text = AccountSubtitle(card.User, title, latest == null ? "今日无运行记录" : $"{latest.StartTime} · {runs.Length:N0} 条记录");
                    if (reading.Group.Length == 0 && latest != null) card.Group.Text = latest.Group;
                    if (runs.Length != 0) card.Pickups.Text = runs.Sum(run => (long)run.Picks).ToString("N0");
                }
            }
            catch (Exception error)
            {
                App.AppendErrorLog("AccountSessionSummary", error);
                ShowSessionHistoryUnavailable(validCards);
            }
        }

        private static void ShowSessionHistoryUnavailable(IEnumerable<WindowsSessionCard> cards)
        {
            foreach (var card in cards)
                card.Summary.Text = AccountSubtitle(card.User, card.Account.Caption, "今日运行记录暂不可用");
        }

        // ── 用户操作 ─────────────────────────────────────────────────────

        private async Task ToggleHiddenAsync(LocalUserInfo u)
        {
            var r = LocalUserService.SetHidden(u.Name, !u.Hidden);
            Log((r.Ok ? "✔ " : "✘ ") + u.Name + "：" + r.Output, !r.Ok);
            await ReloadAsync();
        }

        private async Task ChangePasswordAsync(LocalUserInfo u)
        {
            var dlg = new ChangePasswordWindow(u.Name, u.PasswordNeverExpires) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true || dlg.Password == null) return;
            var r = await LocalUserService.SetPasswordAsync(u.Name, dlg.Password, dlg.NeverExpire);
            Log((r.Ok ? "✔ " : "✘ ") + u.Name + "：" + r.Output, !r.Ok);
            if (!r.Ok) return;
            foreach (var account in App.Config.Accounts.Where(a => string.Equals(a.UserName,u.Name,StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.RdpUserName,u.Name,StringComparison.OrdinalIgnoreCase)))
                ConfigStore.SetPassword(account, dlg.Password);
            ConfigStore.Save(App.Config);
            await ReloadAsync();
        }

        private async Task ToggleExpireAsync(LocalUserInfo u)
        {
            var r = await LocalUserService.SetPasswordNeverExpiresAsync(u.Name, !u.PasswordNeverExpires);
            Log((r.Ok ? "✔ " : "✘ ") + u.Name + " 密码策略：" + r.Output, !r.Ok);
            await ReloadAsync();
        }

        private async Task DeleteUserAsync(LocalUserInfo u)
        {
            if (!Dialogs.Confirm(
                "确定删除账户「" + u.Name + "」吗？\n\n" +
                "这会永久删除该用户的配置文件与个人数据，且不可恢复。\n" +
                "对应的本机 SoulLink 连接也会移除。删除成功后可另选是否清理 SoulLink 关联数据。\n" +
                "如果该用户正在挂机，请先关闭其会话。",
                "删除 Windows 账户（危险操作）", true))
                return;

            // ★ 删除前检测活动/断开会话：该账户可能仍有 RDP 会话在线。
            //   实测 net user X /delete 即使有会话也能删掉（exit 0），但删掉后
            //   那些会话会失去账户（变成孤儿会话），中控台里已打开的连接也会失效。
            //   所以这里明确告知后果，而不是让用户点完才发现画面断了。
            try
            {
                var sessions = await SessionService.QueryAsync();
                var live = sessions
                    .Where(s => string.Equals(SessionService.BareName(s.UserName), u.Name,
                        StringComparison.OrdinalIgnoreCase)
                        && (s.IsActive || s.IsDisconnected))
                    .ToList();
                if (live.Count > 0)
                {
                    var states = live.Select(s => s.Badge).Distinct().ToList();
                    if (!Dialogs.Confirm(
                        "该账户当前还有会话处于在线/断开状态（" + string.Join("、", states) + "）。\n\n" +
                        "删除 Windows 账户后，这些会话将失去账户，对应的本机 SoulLink 连接也会移除。\n" +
                        "确定继续删除吗？",
                        "删除 Windows 账户（仍有活动会话）", true))
                        return;
                }
            }
            catch { /* 会话查询失败不阻断删除 */ }

            var r = await LocalUserService.DeleteAsync(u.Name);
            Log((r.Ok ? "✔ " : "✘ ") + "删除 " + u.Name + "：" + r.Output, !r.Ok);

            if (r.Ok)
            {
                var removed = AccountConfigurationRemoval.LocalWindowsAccounts(App.Config, u.Name);
                foreach (var account in removed)
                {
                    if (AccountConfigurationRemoval.Detach(App.Config, account))
                        LanAgentHost.AccountRemoved(account);
                }
                AccountConfigurationRemoval.CancelPending(App.Config, u.Name);
                ConfigStore.Save(App.Config);
                if (Application.Current?.MainWindow is MainWindow main)
                    main.ConsoleView.OnAccountsRemoved(removed);
                Dialogs.OfferRemovedAccountCleanup(u.Name, removed);
            }
            await ReloadAsync();
        }

        // ── 新建用户 ─────────────────────────────────────────────────────

        private void NewField_TextChanged(object sender, TextChangedEventArgs e) => ValidateNewUser();
        private void NewPassword_Changed(object sender, RoutedEventArgs e) => ValidateNewUser();
        /// <summary>
        /// 实时校验「新建用户」表单。
        ///
        /// ★★ 3.1.11 交互修正（用户实测原话）：
        ///    「创建用户按钮无法点击，不能创建用户」
        ///    「没有点击动作，不能点的时候没有变灰色。交互性太差。」
        ///    以前不满足条件时直接 BtnCreateUser.IsEnabled = false —— 禁用控件收不到鼠标事件，
        ///    用户点上去毫无反馈；而且按钮只是变淡，看上去仍然能点。
        ///    现在改成 IsBlocked（按钮始终可点、外观置灰），并把「还差哪一项」写进提示行；
        ///    用户真去点，也会看到明确的说明，而不是静默无反应。
        /// </summary>
        private bool ValidateNewUser()
        {
            string user = NewUserBox.Text?.Trim() ?? "", pwd = NewPwdBox.Password ?? "", pwd2 = NewPwd2Box.Password ?? "";
            string error = user.Length == 0 ? "" : LocalUserService.ValidateUserName(user) ?? "";
            if (error.Length == 0 && pwd.Length > 0) error = LocalUserService.ValidatePassword(pwd,user) ?? "";
            if (error.Length == 0 && pwd2.Length > 0 && pwd != pwd2) error = "两次输入的密码不一致";

            bool ready = user.Length > 0 && pwd.Length > 0 && pwd == pwd2 && error.Length == 0;

            // 提示行：有错说错；没错但没填完就说"还差什么"，别让用户猜。
            NewValidText.Text = error.Length > 0 ? error : (ready ? "" : MissingHint(user, pwd, pwd2));

            BtnCreateUser.IsBlocked = !ready;
            BtnCreateUser.BlockedHint = error.Length > 0 ? error : MissingHint(user, pwd, pwd2);
            return ready;
        }

        /// <summary>列出还差哪几项，用逗号连起来（用户点不可用按钮时看到的就是这句）。</summary>
        private static string MissingHint(string user, string pwd, string pwd2)
        {
            var missing = new System.Collections.Generic.List<string>();
            if (user.Length == 0) missing.Add("Windows 用户名");
            if (pwd.Length == 0) missing.Add("密码");
            else if (pwd2.Length == 0) missing.Add("再次输入密码");
            return missing.Count == 0 ? "表单还没填完" : "还差：" + string.Join("、", missing);
        }
        private async void CreateUser_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateNewUser()) return;
            string user = NewUserBox.Text.Trim(), pwd = NewPwdBox.Password, nick = NewNickBox.Text?.Trim() ?? "";
            // ★ 3.1.11：创建过程用 IsBlocked 挡住重复点击，不用 IsEnabled=false。
            //   禁用会让按钮在"创建中"这几秒里再次变成点不动的死角；
            //   IsBlocked 给的是同样的灰底不可点，但点了会说"正在创建，请稍候"。
            BtnCreateUser.IsBlocked = true;
            BtnCreateUser.BlockedHint = "正在创建，请稍候…";
            BtnCreateUser.Content = "创建中…";
            try
            {
                var spec = new LocalUserService.CreateSpec { UserName=user, Password=pwd, AddToAdministrators=NewAdminCheck.IsChecked==true, AddToRemoteDesktopUsers=NewRemoteCheck.IsChecked==true, Hide=NewHideCheck.IsChecked==true, PasswordNeverExpires=NewNeverExpireCheck.IsChecked==true };
                var result = await LocalUserService.CreateAsync(spec);
                if (!result.Ok) { NewValidText.Text=result.Output; Log("创建失败："+result.Output,true); return; }
                if (NewConfigCheck.IsChecked==true) AccountProvisioner.Persist(AccountProvisioner.Create(user,pwd,nick,App.Config.Accounts));
                Log("已创建账户："+user);
                NewUserBox.Clear(); NewPwdBox.Clear(); NewPwd2Box.Clear(); NewNickBox.Clear();
                await ReloadAsync();
                NewHostText.Text = "连接地址：" + AccountProvisioner.NextLoopbackHost(App.Config.Accounts);
                if (Application.Current?.MainWindow is MainWindow main) main.ConsoleView.RebuildUserList();
            }
            catch (Exception ex) { NewValidText.Text=ex.Message; Log("创建失败："+ex.Message,true); }
            finally { BtnCreateUser.Content="创建用户"; ValidateNewUser(); }
        }

        // ── RDP Wrapper ──────────────────────────────────────────────────

        private void RefreshWrapStatus()
        {
            try
            {
                var st = RdpWrapService.GetStatus(WrapDirBox.Text?.Trim() ?? "");
                WrapStatusText.Text = st.Summary;
                WrapStatusText.Foreground = st.Installed && st.DllLoaded
                    ? UiBrush.Get("MintBrush")
                    : st.Installed ? UiBrush.Get("AmberBrush")
                                   : UiBrush.Get("TextSecondary");

                WrapDetail.Text =
                    (st.DllExists ? "DLL✓" : "DLL✗") +
                    " · 服务" + (st.ServiceRunning ? "运行" : "停止") +
                    " · 已加载" + (st.DllLoaded ? "✓" : "✗") +
                    " · " + (string.IsNullOrWhiteSpace(st.CurrentServiceDll) ? "未设置" : st.CurrentServiceDll) +
                    (RdpWrapService.HasBackup() ? "  [已备份原始值]" : "  [无备份]");
            }
            catch (Exception ex) { Log("读取 RDP Wrapper 状态失败：" + ex.Message, true); }
        }

        private void BtnBrowseWrap_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = "选择 RDP Wrapper 安装目录",
                    SelectedPath = System.IO.Directory.Exists(WrapDirBox.Text)
                        ? WrapDirBox.Text : RdpWrapService.DefaultWrapDir
                };
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    WrapDirBox.Text = dlg.SelectedPath;
                    RefreshWrapStatus();
                }
            }
            catch (Exception ex) { Log("选择目录失败：" + ex.Message, true); }
        }

        /// <summary>
        /// 一键安装 / 更新 RDP Wrapper。
        ///
        /// ★ 用户诉求（原话）：「每次更新系统，导入 0 开头的注册表就可以使用多用户了」
        ///   「确保能使用，越简单越好，我每次都要去找文件，然后还得重启」。
        ///
        ///   所以这里做到：
        ///     ① 目录自动探测，不用手动找 RDP Wrap 目录
        ///     ② 注册表双写 CurrentControlSet + 实际 ControlSet00x（等同官方 0-*.reg）
        ///     ③ 不重启电脑，只重启 TermService
        ///     ④ 结果如实显示，不再"永远成功"
        /// </summary>
        private async void BtnInstallWrap_Click(object sender, RoutedEventArgs e)
        {
            // ① 目录：优先用输入框；为空时自动探测；都找不到就用默认目录（会自动创建+释放）
            string dir = WrapDirBox.Text?.Trim() ?? "";

            if (dir.Length == 0)
                dir = RdpWrapService.ConfiguredWrapDir() ?? RdpWrapService.DefaultWrapDir;
            if (!Path.IsPathFullyQualified(dir))
            {
                Log("请选择完整的本地安装目录。", true);
                return;
            }
            WrapDirBox.Text = dir;

            int running = RdpWrapService.CountActiveRdpSessions();

            string tip = running > 0
                ? "检测到 " + running + " 个正在活动的远程会话。\n\n" +
                  "重启远程桌面服务会让这些会话短暂断开，服务恢复后可重新连接。\n" +
                  "如果现在正在挂机，建议稍后再操作。\n\n"
                : "";

            if (!Dialogs.Confirm(
                "将把 TermService 指向：" + Environment.NewLine
                + System.IO.Path.Combine(dir, "TermWrap.dll") + Environment.NewLine + Environment.NewLine
                + tip +
                "不需要重启电脑，只会重启远程桌面服务。继续吗？",
                "安装 / 更新 RDP Wrapper", false))
                return;

            await RunWrapOperationAsync("正在安装并重启服务…", () => RdpWrapService.InstallAsync(dir, autoRestart: true));
        }

        private Task RunWrapOperationAsync(string progress, Func<Task<(bool ok, string message)>> operation) =>
            RunRemoteDesktopOperationAsync(progress, operation, message => WrapStatusText.Text = message, (ok, message) =>
            {
                RefreshWrapStatus();
                if (!ok)
                {
                    WrapStatusText.Text = "操作失败";
                    WrapStatusText.Foreground = UiBrush.Get("RoseBrush");
                    WrapDetail.Text = message;
                }
            });

        private async Task RunRemoteDesktopOperationAsync(string progress, Func<Task<(bool ok, string message)>> operation,
            Action<string> showProgress, Action<bool, string> showResult, string? logComponent = null)
        {
            SetRemoteDesktopOperationControlsEnabled(false);
            try
            {
                Log(progress);
                showProgress(progress);
                (bool ok, string message) result;
                try
                {
                    result = await operation();
                    Log((result.ok ? "✔ " : "✘ ") + result.message, !result.ok, logComponent);
                }
                catch (Exception ex)
                {
                    result = (false, ex.GetBaseException().Message);
                    Log(result.message, true, logComponent);
                }
                showResult(result.ok, result.message);
            }
            finally
            {
                SetRemoteDesktopOperationControlsEnabled(true);
            }
        }

        private void SetRemoteDesktopOperationControlsEnabled(bool enabled)
        {
            _rdpOperationRunning = !enabled;
            BtnInstallWrap.IsEnabled = BtnRestoreWrap.IsEnabled = BtnBrowseWrap.IsEnabled = WrapDirBox.IsEnabled = enabled;
            UpdateRdpPolicyEditor();
        }

        private async void BtnRestoreWrap_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(
                "恢复 TermService 为系统默认的 termsrv.dll？\n\n" +
                "这会关闭多用户同时远程登录的能力，并重启服务（当前 RDP 会话会断开）。",
                "恢复默认配置", true))
                return;

            await RunWrapOperationAsync("正在恢复配置并重启服务…", () => RdpWrapService.RestoreAsync(autoRestart: true));
        }
    }
}
