using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.OfficialData;

internal sealed partial class OfficialDataView
{
    private readonly StackPanel _signEditor = new();
    private readonly Expander _signSettings = Section("签到设置");
    private readonly Button _saveSignSettings = new() { Content = "保存设置", Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(0, 0, 12, 0) };
    private readonly CheckBox _signGlobal = new() { Content = "自动签到总开关" };
    private readonly CheckBox _signParticipation = new() { Content = "此账号参与自动签到" };
    private readonly TextBox _signTime = new() { Width = 84, MaxLength = 5 };
    private readonly ComboBox _signForum = CreatePicker(nameof(ForumChoice.Name));
    private readonly UniformGrid _gameProjects = ProjectGrid();
    private readonly UniformGrid _communityProjects = ProjectGrid();
    private readonly Dictionary<string, CheckBox> _projectInputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBlock _signSettingsStatus = Status();
    private readonly Expander _signHistory;
    private readonly StackPanel _signHistoryRows = new();
    private readonly TextBlock _signHistoryStatus = Text("");
    private CancellationTokenSource? _signSettingsRead;
    private CancellationTokenSource? _signHistoryRead;
    private CancellationTokenSource? _manualSignWait;
    private readonly Func<AppDialog, bool>? _showSignConfirmation;
    private Window? _signConfirmation;
    private string? _signAccount;
    private bool _signStored;
    private MiyousheSignPreferences.Options? _signOptions;

    private sealed record ForumChoice(string Id, string Name);

    private void AddSignSettings(Panel content)
    {
        var automatic = new StackPanel();
        automatic.Children.Add(Heading("自动签到"));
        var fields = new WrapPanel { Margin = new Thickness(0, 4, -14, 0) };
        _signGlobal.Margin = _signParticipation.Margin = new Thickness(0, 4, 14, 4);
        fields.Children.Add(_signGlobal);
        fields.Children.Add(_signParticipation);
        automatic.Children.Add(fields);

        var schedule = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var time = InlineField("每日签到时间", _signTime);
        time.Margin = new Thickness(0, 0, 12, 0);
        schedule.Children.Add(time);
        _signTime.ToolTip = "输入 24 小时制时间，例如 08:05。";
        _signTime.TextAlignment = TextAlignment.Center;
        var zone = Text("主程序本地时间，所有账号共用");
        zone.Margin = new Thickness(0, 4, 0, 4);
        zone.VerticalAlignment = VerticalAlignment.Center;
        schedule.Children.Add(zone);
        automatic.Children.Add(schedule);

        var games = new StackPanel();
        games.Children.Add(Heading("游戏签到项目"));
        games.Children.Add(_gameProjects);
        if (_region == "cn")
        {
            games.Margin = new Thickness(0, 12, 0, 0);
            automatic.Children.Add(games);
            var community = new StackPanel();
            var title = new WrapPanel();
            title.Children.Add(Heading("酒馆任务"));
            var mode = Text("仅手动签到时执行");
            mode.SetResourceReference(TextBlock.ForegroundProperty, "DesktopAccent");
            mode.Margin = new Thickness(0);
            mode.VerticalAlignment = VerticalAlignment.Center;
            title.Children.Add(mode);
            community.Children.Add(title);
            community.Children.Add(_communityProjects);
            _signForum.ItemsSource = MiyousheCatalog.Forums.Select(item => new ForumChoice(item.Key, item.Value.Name)).ToArray();
            _signForum.SelectedValuePath = nameof(ForumChoice.Id);
            var forum = InlineField("酒馆讨论区", _signForum);
            forum.Margin = new Thickness(0, 7, 0, 10);
            community.Children.Add(forum);
            var note = Text("勾选「点赞」后，将用当前米游社账号实际点赞帖子。\n酒馆任务不会自动发帖或发消息。");
            note.Margin = new Thickness(9, 0, 0, 0);
            note.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            var notice = new Border { Child = note, BorderThickness = new Thickness(3, 0, 0, 0) };
            notice.SetResourceReference(Border.BorderBrushProperty, "AmberBrush");
            community.Children.Add(notice);
            _signEditor.Children.Add(SignGroups(automatic, community));
        }
        else _signEditor.Children.Add(SignGroups(automatic, games));

        _saveSignSettings.SetResourceReference(StyleProperty, "PrimaryButton");
        _saveSignSettings.Click += async (_, _) => await RunAsync(SaveSignSettingsAsync);
        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(_saveSignSettings);
        _signSettingsStatus.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(_signSettingsStatus);

        var settings = new StackPanel();
        settings.Children.Add(_signEditor);
        settings.Children.Add(footer);
        _signSettings.IsExpanded = true;
        _signSettings.Content = settings;
        content.Children.Add(_signSettings);

        _signHistory.Margin = new Thickness(0, 12, 0, 0);
        var history = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        history.Children.Add(_signHistoryStatus);
        history.Children.Add(_signHistoryRows);
        _signHistory.Content = history;
        _signHistory.Expanded += (_, _) => LoadSignHistory();
        _signHistory.Collapsed += (_, _) => CancelRead(ref _signHistoryRead);
        content.Children.Add(_signHistory);
        UpdateAvailability();
    }

    private static UniformGrid ProjectGrid()
    {
        var projects = new UniformGrid { Columns = 1, Margin = new Thickness(0, 4, 0, 0) };
        projects.SizeChanged += (_, e) => projects.Columns = e.NewSize.Width >= 284 ? 2 : 1;
        return projects;
    }

    private static Grid SignGroups(StackPanel first, StackPanel second)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, -10, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var group in new[] { first, second })
        {
            var surface = new Border
            {
                Child = group, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 10, 10, 0), Padding = new Thickness(14, 12, 14, 12)
            };
            surface.SetResourceReference(Border.BackgroundProperty, "FieldBackground");
            surface.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
            grid.Children.Add(surface);
        }
        grid.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            bool wide = e.NewSize.Width >= 680;
            Grid.SetColumnSpan(grid.Children[0], wide ? 1 : 2);
            Grid.SetColumnSpan(grid.Children[1], wide ? 1 : 2);
            Grid.SetRow(grid.Children[1], wide ? 0 : 1);
            Grid.SetColumn(grid.Children[1], wide ? 1 : 0);
        };
        return grid;
    }

    private bool ConfirmSignAccountChange()
    {
        if (_signAccount == null || SignChanges() == null ||
            string.Equals((_accounts.SelectedItem as Account)?.UserName, _signAccount, StringComparison.OrdinalIgnoreCase)) return true;

        return ConfirmSign("尚未保存签到设置", "切换账号会舍弃当前账号未保存的签到设置。是否继续？");
    }

    private void RestoreSignAccountSelection()
    {
        bool refreshing = _refreshing;
        _refreshing = true;
        try
        {
            _accounts.SelectedItem = _accounts.Items.OfType<Account>().FirstOrDefault(account =>
                string.Equals(account.UserName, _signAccount, StringComparison.OrdinalIgnoreCase));
        }
        finally { _refreshing = refreshing; }
    }

    private bool ConfirmSign(string title, string message)
    {
        var dialog = new AppDialog(title, message, confirmation: true);
        _signConfirmation = dialog;
        try
        {
            if (_showSignConfirmation != null) return _showSignConfirmation(dialog);
            dialog.Owner = Window.GetWindow(this);
            return dialog.ShowDialog() == true;
        }
        finally { if (ReferenceEquals(_signConfirmation, dialog)) _signConfirmation = null; }
    }

    private void RefreshSignAccount(string? account, CancellationToken ct)
    {
        if (!string.Equals(_signAccount, account, StringComparison.OrdinalIgnoreCase))
        {
            StopSignReads();
            _signAccount = account;
            _signOptions = null;
            _projectInputs.Clear();
            _gameProjects.Children.Clear();
            _communityProjects.Children.Clear();
            _signHistoryRows.Children.Clear();
            _signHistoryStatus.Text = "";
        }

        CancelRead(ref _signSettingsRead);
        if (account == null) _signSettingsStatus.Text = "请先选择 Windows 账号。";
        else if (SignChanges() == null)
        {
            _signSettingsRead = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _ = ReadSignSettingsAsync(account, _signSettingsRead.Token);
        }
        UpdateAvailability();
        LoadSignHistory();
    }

    private async Task ReadSignSettingsAsync(string account, CancellationToken ct)
    {
        if (_signOptions == null) _signSettingsStatus.Text = "正在读取签到设置…";
        try
        {
            var options = await MiyousheSignPreferences.AccessAsync(account, _region, null, ct);
            ct.ThrowIfCancellationRequested();
            if (SignChanges() != null) return;
            SetSignOptions(options);
            if (_signSettingsStatus.Text != "已保存签到设置。" && _signSettingsStatus.Text != "没有修改。")
                _signSettingsStatus.Text = "";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested) _signSettingsStatus.Text = "签到设置暂时无法读取，请刷新后重试。";
        }
    }

    private void SetSignOptions(MiyousheSignPreferences.Options options)
    {
        var prior = _signOptions;
        _signOptions = options;
        _signGlobal.IsChecked = options.GlobalEnabled;
        _signParticipation.IsChecked = options.AccountEnabled;
        _signTime.Text = options.Time;
        if (_region == "cn") _signForum.SelectedValue = options.ForumId;

        if (prior == null || !prior.Projects.Select(project => project.Id).SequenceEqual(options.Projects.Select(project => project.Id)))
        {
            _projectInputs.Clear();
            _gameProjects.Children.Clear();
            _communityProjects.Children.Clear();
            foreach (var project in options.Projects.OrderBy(project => project.Id switch
            {
                "forum@cn" => 1, "read@cn" => 2, "like@cn" => 3, "share@cn" => 4, _ => 0
            }))
            {
                var field = new CheckBox { Content = project.Name, Margin = new Thickness(0, 4, 0, 4), HorizontalAlignment = HorizontalAlignment.Left };
                _projectInputs.Add(project.Id, field);
                (project.Community ? _communityProjects : _gameProjects).Children.Add(field);
            }
        }
        foreach (var project in options.Projects) _projectInputs[project.Id].IsChecked = project.Enabled;
        UpdateAvailability();
    }

    private MiyousheSignPreferences.Changes? SignChanges()
    {
        if (_signOptions is not { } options) return null;
        bool global = _signGlobal.IsChecked == true;
        bool participation = _signParticipation.IsChecked == true;
        string time = _signTime.Text.Trim();
        string? forum = _region == "cn" ? _signForum.SelectedValue as string : null;
        bool projectsChanged = options.Projects.Any(project => (_projectInputs[project.Id].IsChecked == true) != project.Enabled);
        var changes = new MiyousheSignPreferences.Changes(
            global == options.GlobalEnabled ? null : global,
            participation == options.AccountEnabled ? null : participation,
            time == options.Time ? null : time,
            projectsChanged ? options.Projects.Where(project => _projectInputs[project.Id].IsChecked == true)
                .Select(project => project.Id).ToArray() : null,
            forum == options.ForumId ? null : forum);
        return changes == new MiyousheSignPreferences.Changes() ? null : changes;
    }

    private async Task SaveSignSettingsAsync(string account, CancellationToken ct)
    {
        if (!string.Equals(account, _signAccount, StringComparison.OrdinalIgnoreCase)) return;
        var changes = SignChanges();
        if (changes == null) { _signSettingsStatus.Text = "没有修改。"; return; }
        _signSettingsStatus.Text = "正在保存签到设置…";
        try
        {
            var options = await MiyousheSignPreferences.AccessAsync(account, _region, changes, ct);
            ct.ThrowIfCancellationRequested();
            SetSignOptions(options);
            ApplicationLog.Write(ModuleId, "operation=sign-settings result=saved");
            _signSettingsStatus.Text = "已保存签到设置。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (string.Equals(account, _signAccount, StringComparison.OrdinalIgnoreCase)) _signSettingsStatus.Text = "";
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            ApplicationLog.Write(ModuleId, $"operation=sign-settings result=failed reason={error.GetType().Name}");
            _signSettingsStatus.Text = error is ArgumentException ? error.Message : "设置保存失败，修改仍在此页，可重试。";
        }
    }

    private async Task StartManualSignAsync()
    {
        if (_refreshing || _busy || !_signStored || _signOptions == null || _manualSignWait != null ||
            _tabActivity is not { IsCancellationRequested: false } tab || _signAccount is not { } account) return;
        if (SignChanges() != null)
        {
            _receipt.Text = "签到设置还有未保存的修改。请先保存设置，再执行签到。";
            _signSettingsStatus.Text = _receipt.Text;
            _signSettings.IsExpanded = true;
            _saveSignSettings.BringIntoView();
            if (Window.GetWindow(this)?.IsActive == true) _saveSignSettings.Focus();
            return;
        }

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(tab.Token);
        _manualSignWait = waiting;
        var ct = waiting.Token;
        CancelRead(ref _signSettingsRead);
        UpdateAvailability();
        try
        {
            var options = await MiyousheSignPreferences.AccessAsync(account, _region, null, ct);
            ct.ThrowIfCancellationRequested();
            if (_signOptions?.LoginRevision != options.LoginRevision)
            {
                _receipt.Text = "登录已变化，请核对账号后重新执行。";
                await RefreshAsync(ct);
                return;
            }
            SetSignOptions(options);
            var projects = options.Projects.Where(project => project.Enabled).ToArray();
            if (projects.Length == 0) { _receipt.Text = "请先选择并保存要执行的签到项目。"; return; }
            if (projects.All(project => project.Community) && !options.CommunityAuthorized)
            {
                _receipt.Text = "酒馆权限不完整，请先使用同一米游社账号完成「酒馆扫码授权」。";
                return;
            }

            string message = "将执行已保存的项目：" + string.Join("、", projects.Select(project => project.Name)) + "。";
            if (projects.Any(project => project.Community) && options.ForumId is { } id && MiyousheCatalog.Forums.TryGetValue(id, out var forum))
            {
                string like = projects.Any(project => project.Id == "like@cn") ? "点赞会以当前米游社账号实际点赞帖子。" : "";
                message += $"\n\n酒馆讨论区为{forum.Name}。{like}酒馆任务不会自动发帖或发消息。";
            }
            if (!ConfirmSign("执行 " + account + " 的签到", message)) return;
            ct.ThrowIfCancellationRequested();

            var current = await MiyousheSignPreferences.AccessAsync(account, _region, null, ct);
            ct.ThrowIfCancellationRequested();
            if (!options.SameSelection(current))
            {
                SetSignOptions(current);
                _receipt.Text = "登录、签到项目或讨论区已变更，请核对后重新执行。";
                if (options.LoginRevision != current.LoginRevision) await RefreshAsync(ct);
                return;
            }

            var batch = MiyousheBatchService.QueueManual(account, _region, _moduleActivity, current);
            if (batch == null) { _receipt.Text = "该账号另有签到项目正在执行，请等待上一批结束。"; return; }
            _receipt.Text = "已提交后台签到，正在等待分项结果。";
            _signHistory.IsExpanded = true;
            var results = await batch.Completion.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            int incomplete = results.Count(result => result.State is "failed" or "risk" or "needs_login" or "queued");
            ApplicationLog.Write(ModuleId, $"operation=sign automatic=false items={results.Count} incomplete={incomplete}");
            _receipt.Text = results.Count == 0 ? "没有可执行的签到项目。" : string.Join(" · ",
                results.GroupBy(result => result.State).Select(group => $"{SignLabel(group.Key)} {group.Count()} 项"));
            if (!_busy && !_refreshing) await RefreshAsync(ct);
            else LoadSignHistory();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            ApplicationLog.Write(ModuleId, $"operation=sign automatic=false result=failed reason={error.GetType().Name}");
            _receipt.Text = "签到暂时无法执行，请刷新后重试。";
        }
        finally
        {
            if (ReferenceEquals(_manualSignWait, waiting)) _manualSignWait = null;
            UpdateAvailability();
        }
    }

    private void UpdateSignAvailability(bool ready)
    {
        bool available = ready && _signOptions != null && _manualSignWait == null;
        _saveSignSettings.Visibility = _signEditor.Visibility = _signOptions == null ? Visibility.Collapsed : Visibility.Visible;
        _saveSignSettings.IsEnabled = _signEditor.IsEnabled = available;
        _sign.IsEnabled = available && _signStored;
    }

    private void StopSignReads()
    {
        CancelRead(ref _signSettingsRead);
        CancelRead(ref _signHistoryRead);
        var wait = _manualSignWait;
        _manualSignWait = null;
        wait?.Cancel();
        if (_signConfirmation is { IsVisible: true }) _signConfirmation.Close();
    }

    private void LoadSignHistory()
    {
        CancelRead(ref _signHistoryRead);
        if (!_signHistory.IsExpanded || _tabActivity is not { IsCancellationRequested: false } tab) return;
        if (_signAccount is not { } account) { _signHistoryStatus.Text = "请先选择 Windows 账号。"; return; }
        _signHistoryRead = CancellationTokenSource.CreateLinkedTokenSource(tab.Token);
        _ = ReadSignHistoryAsync(account, _signHistoryRead.Token);
    }

    private async Task ReadSignHistoryAsync(string account, CancellationToken ct)
    {
        _signHistoryStatus.Text = "正在读取最近的分项记录…";
        try
        {
            var items = await MiyousheStore.Shared.QueryTasksAsync(account, limit: 30, ct: ct, region: _region);
            ct.ThrowIfCancellationRequested();
            _signHistoryRows.Children.Clear();
            _signHistoryStatus.Text = items.Count == 0 ? "暂无签到执行记录。" : $"最近 {items.Count} 条分项记录";
            foreach (var item in items)
            {
                var row = new WrapPanel();
                var title = Heading(SignProjectName(item.TaskId) + " · " + SignLabel(item.State), 13);
                title.MinWidth = 194;
                title.SetResourceReference(TextBlock.ForegroundProperty, item.State switch
                {
                    "success" or "already" => "MintBrush",
                    "failed" => "RoseBrush",
                    "risk" or "needs_login" or "unverified" => "AmberBrush",
                    _ => "TextPrimary"
                });
                row.Children.Add(title);
                string time = item.TsMs is > 0 and <= 253402300799999L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(item.TsMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
                var detail = Text(string.Join(" · ", new[] { time, item.GameUid.Length == 0 ? "" : "UID " + item.GameUid, item.Detail }
                    .Where(value => !string.IsNullOrWhiteSpace(value))));
                detail.Margin = new Thickness(0, 2, 0, 2);
                row.Children.Add(detail);
                var line = new Border { Child = row, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 6, 0, 6) };
                line.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
                _signHistoryRows.Children.Add(line);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { if (!ct.IsCancellationRequested) _signHistoryStatus.Text = "签到记录暂时无法读取。"; }
    }

    private static string SignProjectName(string id)
    {
        if (id == "all") return "整批任务";
        if (MiyousheCatalog.Games.TryGetValue(id, out var game)) return MiyousheSignPreferences.ProjectLabel(game);
        return MiyousheCatalog.Community.TryGetValue(id, out var community) ? MiyousheSignPreferences.CommunityLabel(community) : id;
    }

    private static string SignLabel(string state) => state switch
    {
        "success" => "成功",
        "already" => "当日已完成",
        "skipped" => "已跳过",
        "failed" => "失败",
        "needs_login" => "需要重新登录",
        "risk" => "需要验证",
        "queued" => "未执行",
        "unverified" => "完成状态待确认",
        "cancelled" => "已取消",
        _ => "状态待确认"
    };
}
