using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.OfficialData;

internal sealed partial class OfficialDataView : UserControl
{
    private readonly string _region;
    private string ModuleId => _region == "cn" ? MiyousheModules.DomesticId : MiyousheModules.OverseasId;
    private readonly CancellationToken _moduleActivity;
    private readonly ComboBox _accounts = CreatePicker(nameof(Account.Caption));
    private readonly ComboBox _roles = CreatePicker(nameof(RoleChoice.Label));
    private readonly TextBlock _roleHint = Text("");
    private readonly ComboBox _viewingRoles = CreatePicker(nameof(RoleChoice.Label));
    private readonly ComboBox _interval = new() { MinWidth = 95 };
    private readonly TextBlock _login = Text("");
    private readonly TextBlock _receipt = Status();
    private readonly OfficialIncomeHistory _history = new();
    private readonly OfficialSignCalendar _calendar = new();
    private readonly Expander _calendarSection = Section("签到日历");
    private readonly WrapPanel _actions = new();
    private readonly Button? _communityLogin;
    private readonly Button _delete;
    private readonly Button _sign;
    private readonly Button _pull;
    private readonly Button _readRoles;
    private CancellationTokenSource? _tabActivity;
    private CancellationTokenSource? _historyActivity;
    private CancellationTokenSource? _calendarActivity;
    private string? _viewingAccount;
    private Window? _loginWindow;
    private bool _refreshing;
    private bool _busy;

    private sealed record RoleChoice(MiyousheRole Role)
    {
        public string Uid => Role.GameUid;
        public string Label => string.IsNullOrWhiteSpace(Role.Nickname)
            ? $"UID {Uid}"
            : $"{Role.Nickname.Trim()} · UID {Uid}";
    }

    internal OfficialDataView(string region, CancellationToken moduleActivity, Func<AppDialog, bool>? showSignConfirmation = null)
    {
        _region = region;
        _signHistory = Section(region == "cn" ? "签到与酒馆任务记录" : "签到记录");
        _moduleActivity = moduleActivity;
        _showSignConfirmation = showSignConfirmation;
        SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "UiFont");
        var page = new StackPanel();
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = page };
        var accountCard = AddCard(page);
        var header = new DockPanel();
        _sign = new Button { Content = "执行签到", Padding = new Thickness(18, 8, 18, 8), VerticalAlignment = VerticalAlignment.Center };
        _sign.SetResourceReference(StyleProperty, "PrimaryButton");
        _sign.Click += async (_, _) => await StartManualSignAsync();
        DockPanel.SetDock(_sign, Dock.Right);
        header.Children.Add(_sign);
        var identity = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(Heading(region == "cn" ? "米游社国服" : "HoYoLAB 国际服", 19));
        _login.Margin = new Thickness(10, 3, 10, 3);
        AutomationProperties.SetLiveSetting(_login, AutomationLiveSetting.Polite);
        var status = new Border
        {
            Child = _login, Margin = new Thickness(0, 0, 8, 0), CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Center
        };
        status.SetResourceReference(Border.BackgroundProperty, "DesktopRow");
        identity.Children.Add(status);
        header.Children.Add(identity);
        accountCard.Children.Add(header);

        var fields = new UniformGrid { Columns = 1, Margin = new Thickness(0, 6, -12, 0) };
        fields.Children.Add(Field("账号", _accounts));
        var roleField = Field("默认原神角色", _roles, _roleHint);
        fields.Children.Add(roleField);
        fields.Children.Add(Field("摩拉自动拉取间隔", _interval));
        fields.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            bool inline = e.NewSize.Width < 540;
            fields.Columns = inline ? 1 : 3;
            foreach (DockPanel field in fields.Children)
            {
                var label = (TextBlock)field.Children[0];
                DockPanel.SetDock(label, inline ? Dock.Left : Dock.Top);
                label.Width = inline ? 108 : double.NaN;
            }
        };
        accountCard.Children.Add(fields);
        _actions.Margin = new Thickness(0, 8, -8, -4);
        accountCard.Children.Add(_actions);
        _receipt.Margin = new Thickness(0, 9, 0, 0);
        var receiptStyle = new Style(typeof(TextBlock));
        receiptStyle.Triggers.Add(new Trigger
        {
            Property = TextBlock.TextProperty, Value = "",
            Setters = { new Setter(VisibilityProperty, Visibility.Collapsed) }
        });
        _receipt.Style = receiptStyle;
        accountCard.Children.Add(_receipt);

        AddButton(region == "cn" ? "扫码登录" : "官方网页登录", ShowLoginAsync);
        if (region == "cn")
        {
            _communityLogin = AddButton("酒馆扫码授权", ShowCommunityLoginAsync);
            _communityLogin.IsEnabled = false;
            _communityLogin.ToolTip = "当现有登录缺少酒馆权限时，使用同一米游社账号扫码确认。";
        }
        AddButton("导入 BetterGI 凭据", ImportAsync);
        _readRoles = AddButton("更新绑定角色", ReadRolesAsync);
        _pull = AddButton("拉取札记", PullAsync);
        AddButton("刷新", (_, _) => Task.CompletedTask);
        _delete = AddButton("删除登录凭据", DeleteAsync);
        _delete.SetResourceReference(StyleProperty, "DesktopLink");
        _delete.SetResourceReference(ForegroundProperty, "RoseBrush");

        AddSignSettings(AddCard(page));

        var history = AddCard(page);
        var viewedRole = InlineField("查看原神角色", _viewingRoles);
        viewedRole.Margin = new Thickness(0, 0, 0, 8);
        viewedRole.SetBinding(VisibilityProperty, new Binding(nameof(ItemsControl.HasItems))
        {
            Source = _viewingRoles, Converter = new BooleanToVisibilityConverter()
        });
        history.Children.Add(viewedRole);
        _history.Margin = new Thickness(0, 0, 0, 8);
        history.Children.Add(_history);
        _calendarSection.Content = _calendar;
        history.Children.Add(_calendarSection);

        for (int hour = 1; hour <= 6; hour++) _interval.Items.Add(hour + " 小时");
        _interval.SelectedIndex = MiyousheHost.LedgerIntervalHours(App.Config.Settings.MiyousheLedgerIntervalMinutes) - 1;
        _interval.SelectionChanged += (_, _) =>
        {
            if (_tabActivity?.IsCancellationRequested != false || _interval.SelectedIndex < 0) return;
            int minutes = (_interval.SelectedIndex + 1) * 60;
            if (App.Config.Settings.MiyousheLedgerIntervalMinutes == minutes) return;
            App.Config.Settings.MiyousheLedgerIntervalMinutes = minutes;
            ConfigStore.Save(App.Config);
        };
        _accounts.SelectionChanged += async (_, _) =>
        {
            if (_refreshing || _busy || _tabActivity is not { IsCancellationRequested: false } tab) return;
            bool confirmed = ConfirmSignAccountChange();
            if (!ReferenceEquals(_tabActivity, tab) || tab.IsCancellationRequested) return;
            if (!confirmed) { RestoreSignAccountSelection(); return; }
            _receipt.Text = "";
            await RefreshAsync(tab.Token);
        };
        _roles.SelectionChanged += async (_, _) =>
        {
            if (!_refreshing && _roles.SelectedItem is RoleChoice role)
                await RunAsync(async (account, ct) =>
                {
                    if (!await MiyousheService.SetDefaultRoleAsync(account, role.Uid, ct, _region))
                        _receipt.Text = "该角色无法设为默认。";
                });
        };
        _viewingRoles.SelectionChanged += (_, _) =>
        {
            if (!_refreshing) LoadViewedRole();
        };
        _calendarSection.Expanded += (_, _) => LoadCalendar();
        _calendarSection.Collapsed += (_, _) =>
        {
            CancelRead(ref _calendarActivity);
            _calendar.ShowStatus("");
        };
    }

    internal void SetActive(bool active)
    {
        if (!active)
        {
            var activity = _tabActivity;
            _tabActivity = null;
            activity?.Cancel();
            if (_loginWindow is { IsVisible: true }) _loginWindow.Close();
            CancelRead(ref _historyActivity);
            CancelRead(ref _calendarActivity);
            if (_signConfirmation != null) RestoreSignAccountSelection();
            StopSignReads();
            activity?.Dispose();
            _refreshing = false;
            UpdateAvailability();
            return;
        }
        if (_tabActivity != null || _moduleActivity.IsCancellationRequested) return;
        _tabActivity = CancellationTokenSource.CreateLinkedTokenSource(_moduleActivity);
        _refreshing = true;
        var previous = (_accounts.SelectedItem as Account)?.UserName;
        _accounts.ItemsSource = AccountScope.Accounts(App.Config)
            .Where(account => !string.IsNullOrWhiteSpace(account.UserName))
            .DistinctBy(account => account.UserName, StringComparer.OrdinalIgnoreCase).ToArray();
        _accounts.SelectedItem = _accounts.Items.OfType<Account>().FirstOrDefault(account =>
            string.Equals(account.UserName, previous, StringComparison.OrdinalIgnoreCase))
            ?? _accounts.Items.OfType<Account>().FirstOrDefault();
        _refreshing = false;
        _ = RefreshAsync(_tabActivity.Token);
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        _refreshing = true;
        CancelRead(ref _historyActivity);
        CancelRead(ref _calendarActivity);
        _signStored = false;
        _login.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        if (_communityLogin != null) _communityLogin.IsEnabled = false;
        UpdateAvailability();
        RefreshSignAccount((_accounts.SelectedItem as Account)?.UserName, ct);
        try
        {
            _roles.ItemsSource = null;
            _history.ShowStatus("正在读取月度札记…");
            _calendar.ShowStatus("");
            if (_accounts.SelectedItem is not Account account)
            {
                _login.Text = "请先添加可管理的 Windows 账号。";
                _viewingRoles.ItemsSource = null;
                _viewingAccount = null;
                LoadViewedRole();
                return;
            }

            string username = account.UserName;
            _login.Text = "正在读取登录和角色状态…";
            var (roles, reason) = await MiyousheService.GetRolesForUiAsync(username, ct, _region);
            var status = await MiyousheService.LoginStatusAsync(username, ct, _region);
            ct.ThrowIfCancellationRequested();
            string defaultUid = MiyousheService.GetDefaultRole(username, _region);
            var choices = roles.Select(role => new RoleChoice(role)).ToArray();
            _roles.ItemsSource = choices;
            _roles.SelectedItem = choices.FirstOrDefault(role => role.Uid == defaultUid);
            _roles.ToolTip = choices.Length == 0 ? reason : "选择用于自动拉取札记的默认角色";
            string state = status.State switch
            {
                "stored" => "已保存登录",
                "needs_login" => "登录已失效",
                "not_logged_in" => "未登录",
                _ => status.Detail
            };
            _login.Text = state + (status.AidMasked.Length == 0 ? "" : " · " + status.AidMasked);
            _login.SetResourceReference(TextBlock.ForegroundProperty, status.State switch
            {
                "stored" => "MintBrush", "needs_login" => "AmberBrush", _ => "TextPrimary"
            });
            _delete.IsEnabled = status.State != "not_logged_in";
            _signStored = _readRoles.IsEnabled = status.State == "stored";
            if (_communityLogin != null) _communityLogin.IsEnabled = _signStored;
            _pull.IsEnabled = status.State == "stored" && _roles.SelectedItem != null;

            string? previousUid = string.Equals(_viewingAccount, username, StringComparison.OrdinalIgnoreCase)
                ? (_viewingRoles.SelectedItem as RoleChoice)?.Uid : null;
            _viewingAccount = username;
            _viewingRoles.ItemsSource = choices;
            _viewingRoles.SelectedItem = choices.FirstOrDefault(role => role.Uid == previousUid)
                ?? choices.FirstOrDefault(role => role.Uid == defaultUid) ?? choices.FirstOrDefault();
            LoadViewedRole();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested)
            {
                _viewingAccount = null;
                _viewingRoles.ItemsSource = null;
                _login.Text = "本地账号数据暂时无法读取。";
                _history.ShowStatus("暂时无法读取月度札记。");
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _refreshing = false;
                UpdateAvailability();
            }
        }
    }

    private void LoadViewedRole()
    {
        CancelRead(ref _historyActivity);
        if (_tabActivity is { IsCancellationRequested: false } tab && _accounts.SelectedItem is Account account &&
            _viewingRoles.SelectedItem is RoleChoice selected)
        {
            _history.ShowStatus("正在读取月度札记…");
            _historyActivity = CancellationTokenSource.CreateLinkedTokenSource(tab.Token);
            _ = LoadHistoryAsync(account.UserName, selected.Uid, _historyActivity.Token);
        }
        else _history.ShowStatus("暂无可查看的角色。");
        LoadCalendar();
    }

    private void LoadCalendar()
    {
        CancelRead(ref _calendarActivity);
        if (!_calendarSection.IsExpanded) return;
        if (_tabActivity is { IsCancellationRequested: false } tab && _accounts.SelectedItem is Account account &&
            string.Equals(_viewingAccount, account.UserName, StringComparison.OrdinalIgnoreCase) &&
            _viewingRoles.SelectedItem is RoleChoice selected)
        {
            _calendar.ShowStatus("正在读取签到日历…");
            _calendarActivity = CancellationTokenSource.CreateLinkedTokenSource(tab.Token);
            _ = LoadCalendarAsync(account.UserName, selected.Role, _calendarActivity.Token);
        }
        else _calendar.ShowStatus("请选择可查看的角色。");
    }

    private async Task LoadHistoryAsync(string account, string uid, CancellationToken ct)
    {
        try
        {
            var history = await MiyousheStore.Shared.QueryMonthlyHistoryAsync(account, uid, ct);
            ct.ThrowIfCancellationRequested();
            if (history == null) _history.ShowStatus("暂时无法读取月度札记。");
            else _history.SetHistory(history);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { if (!ct.IsCancellationRequested) _history.ShowStatus("暂时无法读取月度札记。"); }
    }

    private async Task LoadCalendarAsync(string account, MiyousheRole role, CancellationToken ct)
    {
        try
        {
            var credential = await MiyousheCredentialStore.LoadAsync(account, _region, ct);
            ct.ThrowIfCancellationRequested();
            if (credential == null)
            {
                _calendar.ShowStatus("请先登录对应区服。");
                return;
            }
            var result = await MiyousheService.Client(null, _region).ReadSignCalendarAsync(account, credential, role, ct);
            ct.ThrowIfCancellationRequested();
            _calendar.SetMonth(OfficialSignMonth.From(result), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (MiyousheRequestException ex) { if (!ct.IsCancellationRequested) _calendar.ShowStatus(ex.Message); }
        catch (Exception) { if (!ct.IsCancellationRequested) _calendar.ShowStatus("签到日历暂时无法读取。"); }
    }

    private static void CancelRead(ref CancellationTokenSource? source)
    {
        if (source == null) return;
        source.Cancel();
        source.Dispose();
        source = null;
    }

    private async Task RunAsync(Func<string, CancellationToken, Task> action)
    {
        if (_busy || _refreshing || _manualSignWait != null || _tabActivity is not { IsCancellationRequested: false } tab ||
            _accounts.SelectedItem is not Account account) return;
        var ct = tab.Token;
        _busy = true;
        UpdateAvailability();
        _receipt.Text = "";
        try
        {
            ct.ThrowIfCancellationRequested();
            await action(account.UserName, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested)
            {
                ApplicationLog.Write(ModuleId, $"operation={action.Method.Name} result=failed reason={error.GetType().Name}", account.Id);
                _receipt.Text = error is MiyousheRequestException ? error.Message : "操作未完成，请刷新后重试。";
            }
        }
        finally { _busy = false; UpdateAvailability(); }
        if (!ct.IsCancellationRequested) await RefreshAsync(ct);
    }

    private void UpdateAvailability()
    {
        bool ready = _tabActivity?.IsCancellationRequested == false && !_busy && !_refreshing;
        _accounts.IsEnabled = ready;
        _actions.IsEnabled = _roles.IsEnabled = ready && _manualSignWait == null && _accounts.SelectedItem is Account;
        _roleHint.Visibility = _roles.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
        _roleHint.Text = _refreshing ? "读取中…" : _roles.HasItems ? "请选择角色" : "暂无角色";
        _viewingRoles.IsEnabled = ready && _viewingRoles.HasItems;
        UpdateSignAvailability(ready);
    }

    private Task ShowLoginAsync(string account, CancellationToken ct) => ShowLoginAsync(account, communityOnly: false);

    private Task ShowCommunityLoginAsync(string account, CancellationToken ct) => ShowLoginAsync(account, communityOnly: true);

    private Task ShowLoginAsync(string account, bool communityOnly)
    {
        _loginWindow = _region == "cn"
            ? new MiyousheQrWindow(account, "cn", communityOnly: communityOnly)
            : new HoYoLabLoginWindow(account);
        _loginWindow.Owner = Window.GetWindow(this);
        try { _loginWindow.ShowDialog(); }
        finally { _loginWindow = null; }
        return Task.CompletedTask;
    }

    private async Task ImportAsync(string account, CancellationToken ct)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 BetterGI 目录" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        ct.ThrowIfCancellationRequested();
        var probe = MiyousheImporter.Probe(account, dialog.FolderName);
        if (!probe.Ok) { _receipt.Text = probe.Detail; return; }
        var owner = Window.GetWindow(this);
        var confirmation = new AppDialog("导入 BetterGI 凭据", $"将选中目录的凭据导入 {account} 的{(_region == "cn" ? "国服" : "国际服")}账号？",
            confirmation: true) { Owner = owner };
        if (confirmation.ShowDialog() != true) return;
        ct.ThrowIfCancellationRequested();
        var result = await MiyousheImporter.ImportAsync(account, dialog.FolderName, verify: true, ct, _region);
        ct.ThrowIfCancellationRequested();
        ApplicationLog.Write(ModuleId, $"operation=import success={result.Ok}");
        _receipt.Text = result.Detail;
        string? check = result.Items.FirstOrDefault()?.SelfCheck;
        if (!string.IsNullOrEmpty(check)) _receipt.Text += " · " + check;
    }

    private Task DeleteAsync(string account, CancellationToken ct)
    {
        var dialog = new AppDialog("删除登录凭据", $"删除 {account} 当前区服的登录凭据？已归档的签到和札记记录会保留。",
            confirmation: true, danger: true) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            ct.ThrowIfCancellationRequested();
            bool deleted = MiyousheCredentialStore.Delete(account, _region);
            ApplicationLog.Write(ModuleId, $"operation=delete success={deleted}");
            _receipt.Text = deleted
                ? "登录凭据已删除。" : "无法删除本地登录凭据。";
        }
        return Task.CompletedTask;
    }

    private async Task ReadRolesAsync(string account, CancellationToken ct)
    {
        var credential = await MiyousheCredentialStore.LoadAsync(account, _region, ct);
        if (credential == null) { _receipt.Text = "请先登录。"; return; }
        var roles = await MiyousheService.Client(null, _region).GetRolesAsync(account, credential, ct);
        ct.ThrowIfCancellationRequested();
        if (roles.Count == 1 && MiyousheService.GetDefaultRole(account, _region).Length == 0)
            MiyousheService.SaveDefaultRole(account, roles[0].GameUid, _region, requireSelectedRegion: false);
        _receipt.Text = $"已读取 {roles.Count} 个原神角色。";
    }

    private async Task PullAsync(string account, CancellationToken ct)
    {
        var result = await MiyousheService.RunForAccountAsync(account, false, true, ct, retryLogin: true, region: _region);
        ct.ThrowIfCancellationRequested();
        ApplicationLog.Write(ModuleId, $"operation=ledger automatic=false success={result.ok}");
        _receipt.Text = result.ok ? $"札记已更新，新增 {result.entries} 条流水。" : result.error ?? "札记暂时无法拉取。";
    }

    private Button AddButton(string text, Func<string, CancellationToken, Task>? action = null)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 4, 8, 4), MinHeight = 32 };
        button.SetResourceReference(StyleProperty, "GhostButton");
        if (action != null) button.Click += async (_, _) => await RunAsync(action);
        _actions.Children.Add(button);
        return button;
    }

    private static StackPanel AddCard(Panel page)
    {
        var content = new StackPanel();
        var card = new Border { Child = content, Padding = new Thickness(18, 15, 18, 15), Margin = new Thickness(0, 0, 0, 12) };
        card.SetResourceReference(StyleProperty, "DesktopCard");
        page.Children.Add(card);
        return content;
    }

    private static Expander Section(string title)
    {
        var section = new Expander { Header = Heading(title), Padding = new Thickness(11, 7, 11, 7) };
        section.SetResourceReference(StyleProperty, "DesktopExpander");
        section.SetResourceReference(ForegroundProperty, "TextPrimary");
        AutomationProperties.SetName(section, title);
        return section;
    }

    private static TextBlock Heading(string title, double size = 14)
    {
        var heading = Text(title);
        heading.FontSize = size;
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0, 0, 12, 0);
        heading.VerticalAlignment = VerticalAlignment.Center;
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        return heading;
    }

    private static TextBlock Status()
    {
        var status = Text("");
        status.Margin = new Thickness(0);
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        return status;
    }

    private static DockPanel Field(string label, Control input, TextBlock? hint = null)
    {
        var panel = new DockPanel { Margin = new Thickness(0, 6, 12, 0) };
        var caption = Text(label);
        caption.VerticalAlignment = VerticalAlignment.Center;
        caption.Margin = new Thickness(0, 2, 10, 4);
        panel.Children.Add(caption);
        if (hint == null) panel.Children.Add(input);
        else
        {
            hint.IsHitTestVisible = false;
            hint.VerticalAlignment = VerticalAlignment.Center;
            hint.Margin = new Thickness(12, 0, 34, 0);
            hint.TextWrapping = TextWrapping.NoWrap;
            hint.TextTrimming = TextTrimming.CharacterEllipsis;
            panel.Children.Add(new Grid { Children = { input, hint } });
        }
        AutomationProperties.SetName(input, label);
        return panel;
    }

    private static DockPanel InlineField(string label, Control input)
    {
        var panel = Field(label, input);
        panel.Margin = new Thickness(0);
        panel.MaxWidth = 420;
        panel.HorizontalAlignment = HorizontalAlignment.Left;
        return panel;
    }

    private static ComboBox CreatePicker(string textPath)
    {
        var caption = new FrameworkElementFactory(typeof(TextBlock));
        caption.SetBinding(TextBlock.TextProperty, new Binding(textPath));
        caption.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var picker = new ComboBox
        {
            MinWidth = 120,
            ItemTemplate = new DataTemplate { VisualTree = caption }
        };
        TextSearch.SetTextPath(picker, textPath);
        return picker;
    }

    private static TextBlock Text(string content)
    {
        var text = new TextBlock
        {
            Text = content,
            Margin = new Thickness(0, 2, 0, 4),
            TextWrapping = TextWrapping.Wrap
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return text;
    }
}
