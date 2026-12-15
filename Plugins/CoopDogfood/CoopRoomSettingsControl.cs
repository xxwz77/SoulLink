using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopRoomSettingsControl : StackPanel
{
    private readonly CoopRoomSettingsApi _api;
    private const int BeijingOffset = 480;
    private readonly TextBox _name = new() { MaxLength = 120, MinWidth = 180 };
    private readonly ComboBox _mode = new() { MinWidth = 180, ItemsSource = new[] { "协助模式", "优先模式" } };
    private readonly TextBox _assistAfter = new() { Width = 115, MaxLength = 5 };
    private readonly TextBox _offset = new() { Width = 115, MaxLength = 6 };
    private readonly StackPanel _roster = new() { MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly WrapPanel _members = new();
    private readonly TextBox _memberName = new() { MinWidth = 180 };
    private readonly Button _addMember = new() { Content = "添加成员", Margin = new(8, 0, 0, 0) };
    private readonly TextBlock _memberHelp = new() { TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel _addMemberRow;
    private readonly Button _save = new() { Content = "保存私人房间", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _delete = new() { Content = "删除私人房间", Margin = new(8, 0, 0, 0) };
    private readonly WrapPanel _adminActions;
    private readonly TextBlock _modeHelp = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) };
    private readonly FrameworkElement _timeRow;
    private CancellationToken _viewToken;
    private object? _session;
    private CoopRoomSettingsApi.Settings? _settings;
    private DateTimeOffset _nextCheck;
    private bool _dirty;
    private bool _loadingForm;
    private int _timeZoneOffset = BeijingOffset;
    private Task _read = Task.CompletedTask;
    private Task _write = Task.CompletedTask;
    private CoopAdminWindow? _managedWindow;
    private Task _closedRoomWork = Task.CompletedTask;
    internal bool IsSaving => !_write.IsCompleted || _managedWindow?.IsWriting == true;
    internal Task Pending => Task.WhenAll(_read, _write, _closedRoomWork, _managedWindow?.Pending ?? Task.CompletedTask);
    internal object? AdminSession => _session is { } session && _settings?.CanManageAll == true && Current(session, _viewToken)
        ? session : null;
    internal event Action<CoopRoomSettingsApi.Settings?>? Changed;
    internal bool MaintenanceActive => _settings?.Maintenance?.Active == true;

    internal CoopRoomSettingsControl(CoopRoomSettingsApi api)
    {
        _api = api;
        Focusable = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        _name.SetResourceReference(StyleProperty, "GlassTextBox");
        _assistAfter.SetResourceReference(StyleProperty, "GlassTextBox");
        _modeHelp.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Children.Add(Field("私人房间名称", _name));
        Children.Add(Field("小号匹配模式", _mode));
        Children.Add(_modeHelp);
        _offset.SetResourceReference(StyleProperty, "GlassTextBox");
        _offset.TextChanged += (_, _) => Edited();
        _timeRow = new StackPanel { Children =
        {
            Field("每天开始协助的时间（HH:mm，可空）", _assistAfter),
            Field("时区（北京时间为 +08:00）", _offset)
        } };
        Children.Add(_timeRow);
        _memberName.SetResourceReference(StyleProperty, "GlassTextBox");
        _addMember.SetResourceReference(StyleProperty, "GhostButton");
        _memberHelp.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _roster.Children.Add(_memberHelp);
        _roster.Children.Add(_members);
        _addMemberRow = Field("成员的 SoulLink 账号", _memberName);
        _addMemberRow.Children.Add(_addMember);
        _roster.Children.Add(_addMemberRow);
        Children.Add(_roster);
        _addMember.Click += (_, _) => AddMember();
        _memberName.TextChanged += (_, _) => Edited();
        _save.SetResourceReference(StyleProperty, "GhostButton");
        _delete.SetResourceReference(StyleProperty, "GhostButton");
        Children.Add(new WrapPanel { Children = { _save, _delete } });
        _adminActions = BuildAdminActions();
        _adminActions.Visibility = Visibility.Collapsed;
        Children.Add(_adminActions);
        Children.Add(_status);
        _name.TextChanged += (_, _) => Edited();
        _assistAfter.TextChanged += (_, _) => Edited();
        _mode.SelectionChanged += (_, _) =>
        {
            bool priority = _mode.SelectedIndex == 1;
            _timeRow.Visibility = priority ? Visibility.Visible : Visibility.Collapsed;
            _modeHelp.Text = priority
                ? "小号优先匹配自己的房间。今天确认走 B 线、完成联机，或到了所设时间后，开始无条件协助其他房间。"
                : "小号可以无条件跨房间匹配。";
            Edited();
        };
        _save.Click += (_, _) => Save();
        _delete.Click += (_, _) => Delete();
        Fill(null);
    }

    internal WrapPanel BuildAdminActions()
    {
        var row = new WrapPanel();
        Add<CoopPotManagementWindow>("盗罐房间与在线角色", (session, authorized) => new(_api, session, authorized, _viewToken));
        Add<CoopSuperRoomSettingsWindow>("管理所有私人房间", (session, authorized) => new(_api, session, authorized, _viewToken));
        Add<CoopFreezeManagementWindow>("联机冻结管理", (session, authorized) => new(_api, session, authorized, _viewToken));
        Add<CoopPermissionManagementWindow>("联机权限管理", (session, authorized) => new(_api, session, authorized, _viewToken));
        Add<CoopMaintenanceWindow>("禁止联机", (session, authorized) => new(_api, session, authorized, _viewToken,
            state =>
            {
                if (ReferenceEquals(AdminSession, session) && _settings != null)
                    Update(_settings with { Maintenance = state });
            }));
        return row;

        void Add<T>(string label, Func<object, Func<bool>, T> create) where T : CoopAdminWindow
        {
            var button = new Button { Content = label, Margin = new(0, 8, 8, 0) };
            button.SetResourceReference(StyleProperty, "GhostButton");
            button.Click += (_, _) => OpenManagedWindow(button, create);
            row.Children.Add(button);
        }
    }

    internal void SetActive(CancellationToken viewToken)
    {
        _viewToken = viewToken;
        _nextCheck = default;
        Refresh();
    }

    internal void Refresh(bool force = false)
    {
        if (_viewToken.IsCancellationRequested) return;
        var session = RemoteLink.CoopOwnerSession;
        if (!ReferenceEquals(session, _session))
        {
            _session = session;
            Update(null, reset: true);
            SetStatus("");
            _nextCheck = default;
        }
        if (session == null || !_read.IsCompleted || IsSaving || !force && DateTimeOffset.UtcNow < _nextCheck) return;
        _read = ReadAsync(session, _viewToken);
    }

    private async Task ReadAsync(object session, CancellationToken ct)
    {
        _nextCheck = DateTimeOffset.UtcNow.AddMinutes(1);
        try
        {
            var settings = await _api.ReadAsync(session, ct);
            if (Current(session, ct)) Update(settings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (Current(session, ct)) Update(null, reset: true);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            if (Current(session, ct))
            {
                _nextCheck = DateTimeOffset.UtcNow.AddSeconds(10);
                SetStatus("暂时无法刷新房间权限与设置。");
            }
        }
    }

    private void AppendMember(string name)
    {
        var choice = new CheckBox { Content = name, IsChecked = true, Margin = new(0, 6, 16, 8) };
        choice.Checked += (_, _) => Edited();
        choice.Unchecked += (_, _) => Edited();
        _members.Children.Add(choice);
    }

    private string[] SelectedMembers() => _members.Children.Cast<CheckBox>()
        .Where(c => c.IsChecked == true).Select(c => (string)c.Content).ToArray();

    private bool AddMember()
    {
        if (_settings?.OwnerRoster?.Names == null) return false;
        string name = _memberName.Text.Trim();
        if (name.Length == 0) { SetStatus("请输入成员的 SoulLink 账号。"); return false; }
        var existing = _members.Children.Cast<CheckBox>().FirstOrDefault(c =>
            string.Equals((string)c.Content, name, StringComparison.OrdinalIgnoreCase));
        if (existing?.IsChecked != true && SelectedMembers().Length >= 32)
        {
            SetStatus("最多可以添加 32 位成员。");
            return false;
        }
        if (existing == null) AppendMember(name);
        else existing.IsChecked = true;
        _memberName.Clear();
        _memberName.Focus();
        return true;
    }

    private void Save()
    {
        if (IsSaving || !_read.IsCompleted || _settings?.CanManage != true || _session is not { } session ||
            !Current(session, _viewToken)) return;
        string mode = _mode.SelectedIndex == 1 ? "priority" : "assist";
        string? assistAfter = null;
        if (mode == "priority" && !string.IsNullOrWhiteSpace(_assistAfter.Text))
        {
            if (!TimeOnly.TryParseExact(_assistAfter.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            {
                SetStatus("开始协助时间请填写 HH:mm。");
                _assistAfter.Focus();
                return;
            }
            assistAfter = start.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        int offset = _timeZoneOffset;
        if (mode == "priority" && !CoopRoomSettingsApi.Room.TryOffset(_offset.Text.Trim(), out offset))
        {
            SetStatus("请输入有效时区，例如 +08:00。");
            _offset.Focus();
            return;
        }
        var room = new CoopRoomSettingsApi.Room(_name.Text.Trim(), mode, assistAfter, offset);
        if (!room.IsValid)
        {
            SetStatus("请输入 1 到 60 个字符的有效房间名称。");
            _name.Focus();
            return;
        }
        if (!string.IsNullOrWhiteSpace(_memberName.Text) && !AddMember()) return;
        if (SelectedMembers().Length > 32) { SetStatus("最多可以添加 32 位成员。"); return; }
        _write = WriteAsync(session, room, _viewToken);
    }

    private void Delete()
    {
        if (IsSaving || !_read.IsCompleted || _settings is not { CanManage: true, Room: { } } ||
            _session is not { } session || !Current(session, _viewToken) || Window.GetWindow(this) is not { } owner) return;
        var before = _settings;
        string note = before.CanManageAll ? "" : "删除后需由管理员重新创建。";
        if (MessageBox.Show(owner, $"删除后，角色下次上线时会进入公共房间。{note}确定删除私人房间吗？", "删除私人房间",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK ||
            !Current(session, _viewToken) || !ReferenceEquals(before, _settings) || !_read.IsCompleted) return;
        _write = WriteAsync(session, null, _viewToken);
    }

    private async Task WriteAsync(object session, CoopRoomSettingsApi.Room? room, CancellationToken ct)
    {
        SetFormEnabled(false);
        SetStatus(room == null ? "正在删除…" : "正在保存…");
        try
        {
            var roster = _settings?.OwnerRoster;
            var names = roster?.Names != null ? SelectedMembers() : null;
            if (names != null && names.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(roster!.Names!))
                names = null;
            var settings = room == null ? await _api.DeleteAsync(session, ct, roster?.Revision)
                : await _api.SaveAsync(session, room, ct, roster?.Revision, names);
            if (!Current(session, ct)) return;
            Update(settings, reset: true);
            SetStatus(room == null ? "私人房间已删除。角色下次上线时默认进入公共房间。"
                : "私人房间已保存。角色下次上线时默认进入这个房间。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            if (Current(session, ct)) Update(null, reset: true);
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
        {
            if (!Current(session, ct)) return;
            SetStatus(e.StatusCode == HttpStatusCode.Conflict
                ? "房间已变更或成员已属于其他房间。请核对后重试。"
                : "请核对房间设置及成员账号。成员需有联机权限，且不能是房主本人。");
            _nextCheck = default;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            if (Current(session, ct)) SetStatus("未确认房间设置已更新，请刷新后重试。");
        }
        finally { SetFormEnabled(_settings?.CanManage == true); }
    }

    private bool Current(object session, CancellationToken ct) => !ct.IsCancellationRequested &&
        ReferenceEquals(_session, session) && ReferenceEquals(RemoteLink.CoopOwnerSession, session);

    private void OpenManagedWindow<T>(Button source, Func<object, Func<bool>, T> create) where T : CoopAdminWindow
    {
        if (AdminSession is not { } session || Window.GetWindow(source) is not { } owner) return;
        if (_managedWindow is T or { IsWriting: true }) { _managedWindow.Activate(); return; }
        CloseManagedWindow();
        var window = create(session, () => ReferenceEquals(AdminSession, session));
        window.Owner = owner;
        _managedWindow = window;
        window.Closed += (_, _) =>
        {
            _closedRoomWork = _closedRoomWork.IsCompleted ? window.Pending : Task.WhenAll(_closedRoomWork, window.Pending);
            _managedWindow = null;
            Refresh(force: true);
        };
        window.Show();
    }

    internal void CloseManagedWindow() => _managedWindow?.Close();

    private void Update(CoopRoomSettingsApi.Settings? settings, bool reset = false)
    {
        var old = _settings;
        if (settings is { CanManage: true, CanManageAll: false } &&
            (settings.Room == null || settings.OwnerRoster == null))
            settings = settings with { CanManage = false };
        // A room save may omit maintenance. A read started before an admin write can also arrive late.
        if (settings != null && old?.Maintenance is { } previous &&
            (reset && settings.Maintenance == null || settings.Maintenance?.Revision < previous.Revision))
            settings = settings with { Maintenance = previous };
        _settings = settings;
        bool manageAll = settings?.CanManageAll == true;
        _adminActions.Visibility = manageAll ? Visibility.Visible : Visibility.Collapsed;
        if (!manageAll) CloseManagedWindow();
        if (settings?.Maintenance is { } state)
        {
            if (_managedWindow is CoopMaintenanceWindow window) window.Sync(state);
            long delay = state.Active ? 15 : Math.Clamp((state.StartsAt ?? state.ServerNow + 60) - state.EstimatedNow, 1, 60);
            _nextCheck = DateTimeOffset.UtcNow.AddSeconds(delay);
        }
        bool changed = old?.OwnerRoster?.Revision != settings?.OwnerRoster?.Revision ||
            (old?.OwnerRoster?.Names == null) != (settings?.OwnerRoster?.Names == null) ||
            old?.OwnerRoster?.Names is { } names && settings?.OwnerRoster?.Names is { } latest &&
            !names.SequenceEqual(latest, StringComparer.Ordinal);
        if (changed && _dirty && !reset && settings?.CanManage == true)
            SetStatus("房间已由其他窗口修改，已重新载入，请重新核对后保存。");
        if (reset || changed || settings?.CanManage != true || !_dirty && (old?.Room != settings.Room || old?.CanManage != true))
            Fill(settings?.Room);
        SetFormEnabled(settings?.CanManage == true);
        if (old?.CanManage != settings?.CanManage || old?.CanManageAll != settings?.CanManageAll ||
            old?.Room != settings?.Room || old?.Maintenance?.Revision != settings?.Maintenance?.Revision ||
            old?.Maintenance?.Active != settings?.Maintenance?.Active) Changed?.Invoke(settings);
    }

    private void Fill(CoopRoomSettingsApi.Room? room)
    {
        _loadingForm = true;
        _name.Text = room?.Name ?? "";
        _mode.SelectedIndex = room?.Mode == "assist" ? 0 : 1;
        _assistAfter.Text = room?.AssistAfter ?? "";
        var roster = _settings?.CanManage == true ? _settings.OwnerRoster : null;
        _members.Children.Clear();
        _memberName.Clear();
        _roster.Visibility = roster == null ? Visibility.Collapsed : Visibility.Visible;
        _addMemberRow.Visibility = roster?.Names == null ? Visibility.Collapsed : Visibility.Visible;
        _memberHelp.Text = roster?.Names == null ? "部分账号不可用，成员名单已保留，请联系管理员核对。"
            : "房间成员（最多 32 位）　取消勾选可移除成员，保存后生效。";
        if (roster?.Names is { } names)
            foreach (string name in names.Order(StringComparer.CurrentCultureIgnoreCase)) AppendMember(name);
        _timeZoneOffset = room?.TimeZoneOffsetMinutes ?? BeijingOffset;
        var offset = TimeSpan.FromMinutes(Math.Abs(_timeZoneOffset));
        _offset.Text = (_timeZoneOffset < 0 ? "-" : "+") + offset.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        _save.Content = room == null ? "创建私人房间" : "保存私人房间";
        _delete.Visibility = room == null ? Visibility.Collapsed : Visibility.Visible;
        _dirty = false;
        _loadingForm = false;
        SetFormEnabled(_settings?.CanManage == true);
    }

    private void Edited()
    {
        if (_loadingForm) return;
        _dirty = true;
        if (!_viewToken.IsCancellationRequested) SetStatus("");
    }

    private void SetFormEnabled(bool enabled) =>
        _roster.IsEnabled = _save.IsEnabled = _delete.IsEnabled = _name.IsEnabled =
            _mode.IsEnabled = _assistAfter.IsEnabled = _offset.IsEnabled = enabled;

    private void SetStatus(string text)
    {
        _status.Text = text;
        _status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static WrapPanel Field(string label, Control control)
    {
        var row = new WrapPanel { Margin = new(0, 0, 0, 8) };
        var caption = new Label();
        caption.Content = label;
        caption.Target = control;
        caption.MinWidth = 240;
        caption.VerticalAlignment = VerticalAlignment.Center;
        caption.SetResourceReference(Label.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetLabeledBy(control, caption);
        row.Children.Add(caption);
        row.Children.Add(control);
        return row;
    }
}
