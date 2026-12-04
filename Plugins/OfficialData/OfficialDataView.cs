using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.OfficialData;

internal sealed class OfficialDataView : UserControl
{
    private readonly string _region;
    private readonly CancellationToken _moduleActivity;
    private readonly ComboBox _accounts = CreatePicker(nameof(Account.Caption));
    private readonly ComboBox _roles = CreatePicker(nameof(RoleChoice.Label));
    private readonly ComboBox _viewingRoles = CreatePicker(nameof(RoleChoice.Label));
    private readonly ComboBox _interval = new() { MinWidth = 95 };
    private readonly TextBlock _login = Text("");
    private readonly TextBlock _receipt = Text("");
    private readonly OfficialIncomeHistory _history = new();
    private readonly OfficialSignCalendar _calendar = new();
    private readonly Expander _calendarSection = new() { Header = "签到日历", Margin = new Thickness(0, 12, 0, 4) };
    private readonly WrapPanel _actions = new();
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

    internal OfficialDataView(string region, CancellationToken moduleActivity)
    {
        _region = region;
        _moduleActivity = moduleActivity;
        SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "UiFont");
        var content = new StackPanel { Margin = new Thickness(0, 0, 4, 16) };
        var card = new Border { Child = content, Padding = new Thickness(18, 16, 18, 12) };
        card.SetResourceReference(StyleProperty, "DesktopCard");
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = card };

        var label = Text(region == "cn" ? "米游社国服" : "HoYoLAB 国际服");
        label.FontSize = 19;
        label.FontWeight = FontWeights.SemiBold;
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        content.Children.Add(label);

        var fields = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        AddField(fields, "账号", _accounts);
        AddField(fields, "默认原神角色", _roles);
        AddField(fields, "摩拉自动拉取间隔", _interval);
        content.Children.Add(fields);
        content.Children.Add(_login);
        content.Children.Add(_actions);
        content.Children.Add(_receipt);

        AddButton(region == "cn" ? "扫码登录" : "官方网页登录", ShowLoginAsync);
        AddButton("导入 BetterGI 凭据", ImportAsync);
        _delete = AddButton("删除登录凭据", DeleteAsync);
        _readRoles = AddButton("更新绑定角色", ReadRolesAsync);
        _sign = AddButton("执行签到", SignAsync);
        _pull = AddButton("拉取札记", PullAsync);
        AddButton("刷新", (_, _) => Task.CompletedTask);

        var historyControls = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        AddField(historyControls, "查看原神角色", _viewingRoles);
        content.Children.Add(historyControls);
        content.Children.Add(_history);
        _calendarSection.Content = _calendar;
        _calendarSection.SetResourceReference(StyleProperty, "DesktopExpander");
        _calendarSection.SetResourceReference(ForegroundProperty, "TextPrimary");
        content.Children.Add(_calendarSection);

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
            if (_refreshing || _tabActivity == null) return;
            _receipt.Text = "";
            await RefreshAsync(_tabActivity.Token);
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
            if (_loginWindow is { IsVisible: true }) _loginWindow.Close();
            var activity = _tabActivity;
            _tabActivity = null;
            CancelRead(ref _historyActivity);
            CancelRead(ref _calendarActivity);
            activity?.Cancel();
            activity?.Dispose();
            _refreshing = false;
            return;
        }
        if (_tabActivity != null || _moduleActivity.IsCancellationRequested) return;
        _tabActivity = CancellationTokenSource.CreateLinkedTokenSource(_moduleActivity);
        _refreshing = true;
        _accounts.ItemsSource = AccountScope.Accounts(App.Config)
            .Where(account => !string.IsNullOrWhiteSpace(account.UserName))
            .DistinctBy(account => account.UserName, StringComparer.OrdinalIgnoreCase).ToArray();
        _accounts.SelectedIndex = _accounts.Items.Count > 0 ? 0 : -1;
        _refreshing = false;
        _ = RefreshAsync(_tabActivity.Token);
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        _accounts.IsEnabled = _actions.IsEnabled = _roles.IsEnabled = _viewingRoles.IsEnabled = false;
        _refreshing = true;
        CancelRead(ref _historyActivity);
        CancelRead(ref _calendarActivity);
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
            _delete.IsEnabled = status.State != "not_logged_in";
            _sign.IsEnabled = _readRoles.IsEnabled = status.State == "stored";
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
                _accounts.IsEnabled = !_busy;
                _actions.IsEnabled = _roles.IsEnabled = !_busy && _accounts.SelectedItem is Account;
                _viewingRoles.IsEnabled = !_busy && _viewingRoles.HasItems;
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
        if (_busy || _refreshing || _tabActivity == null || _accounts.SelectedItem is not Account account) return;
        var ct = _tabActivity.Token;
        _busy = true;
        _accounts.IsEnabled = _actions.IsEnabled = _roles.IsEnabled = _viewingRoles.IsEnabled = false;
        _receipt.Text = "";
        try
        {
            ct.ThrowIfCancellationRequested();
            await action(account.UserName, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (MiyousheRequestException ex) { _receipt.Text = ex.Message; }
        catch (Exception) { _receipt.Text = "操作未完成，请刷新后重试。"; }
        finally { _busy = false; }
        if (!ct.IsCancellationRequested) await RefreshAsync(ct);
    }

    private Task ShowLoginAsync(string account, CancellationToken ct)
    {
        _loginWindow = _region == "cn" ? new MiyousheQrWindow(account) : new HoYoLabLoginWindow(account);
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
            _receipt.Text = MiyousheCredentialStore.Delete(account, _region)
                ? "登录凭据已删除。" : "无法删除本地登录凭据。";
        }
        return Task.CompletedTask;
    }

    private async Task ReadRolesAsync(string account, CancellationToken ct)
    {
        var credential = await MiyousheCredentialStore.LoadAsync(account, _region, ct);
        if (credential == null) { _receipt.Text = "请先登录。"; return; }
        var roles = await MiyousheService.Client(null, _region).GetRolesAsync(account, credential, ct);
        if (roles.Count == 1 && MiyousheService.GetDefaultRole(account, _region).Length == 0)
            MiyousheService.SaveDefaultRole(account, roles[0].GameUid, _region, requireSelectedRegion: false);
        _receipt.Text = $"已读取 {roles.Count} 个原神角色。";
    }

    private async Task SignAsync(string account, CancellationToken ct)
    {
        var results = await MiyousheBatchService.RunAsync(account, scheduled: false, ct, _region);
        _receipt.Text = results.Count == 0 ? "没有可执行的签到项目。" : string.Join(" · ",
            results.GroupBy(result => result.State).Select(group => $"{SignLabel(group.Key)} {group.Count()} 项"));
    }

    private static string SignLabel(string state) => state switch
    {
        "success" => "成功",
        "already" => "已签",
        "skipped" => "跳过",
        "failed" => "失败",
        "needs_login" => "需登录",
        "risk" => "风控",
        "queued" => "任务繁忙",
        _ => state
    };

    private async Task PullAsync(string account, CancellationToken ct)
    {
        var result = await MiyousheService.RunForAccountAsync(account, false, true, ct, retryLogin: true, region: _region);
        _receipt.Text = result.ok ? $"札记已更新，新增 {result.entries} 条流水。" : result.error ?? "札记暂时无法拉取。";
    }

    private Button AddButton(string text, Func<string, CancellationToken, Task> action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 6, 8, 6) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        button.Click += async (_, _) => await RunAsync(action);
        _actions.Children.Add(button);
        return button;
    }

    private static void AddField(Panel fields, string label, Control input)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 14, 8) };
        panel.Children.Add(Text(label));
        panel.Children.Add(input);
        System.Windows.Automation.AutomationProperties.SetName(input, label);
        fields.Children.Add(panel);
    }

    private static ComboBox CreatePicker(string textPath)
    {
        var caption = new FrameworkElementFactory(typeof(TextBlock));
        caption.SetBinding(TextBlock.TextProperty, new Binding(textPath));
        caption.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var picker = new ComboBox
        {
            MinWidth = 160,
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
