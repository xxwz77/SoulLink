using System;
using System.Globalization;
using System.IO;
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
    private readonly Label _timeLabel = new();
    private readonly Button _save = new() { Content = "保存私人房间", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _delete = new() { Content = "删除私人房间", Margin = new(8, 0, 0, 0) };
    private readonly Button _manageAll = new() { Content = "管理所有私人房间", HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new(0, 8, 8, 0), Visibility = Visibility.Collapsed };
    private readonly Button _manageFreezes = new() { Content = "联机冻结管理", HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new(0, 8, 8, 0), Visibility = Visibility.Collapsed };
    private readonly Button _managePermissions = new() { Content = "联机权限管理", HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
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
        _timeRow = Field("", _assistAfter, _timeLabel);
        Children.Add(_timeRow);
        _save.SetResourceReference(StyleProperty, "GhostButton");
        _delete.SetResourceReference(StyleProperty, "GhostButton");
        _manageAll.SetResourceReference(StyleProperty, "GhostButton");
        _manageFreezes.SetResourceReference(StyleProperty, "GhostButton");
        _managePermissions.SetResourceReference(StyleProperty, "GhostButton");
        Children.Add(new WrapPanel { Children = { _save, _delete } });
        Children.Add(new WrapPanel { Children = { _manageAll, _manageFreezes, _managePermissions } });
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
        _manageAll.Click += (_, _) => OpenManagedWindow<CoopSuperRoomSettingsWindow>(
            (session, authorized) => new(_api, session, authorized, _viewToken));
        _manageFreezes.Click += (_, _) => OpenManagedWindow<CoopFreezeManagementWindow>(
            (session, authorized) => new(_api, session, authorized, _viewToken));
        _managePermissions.Click += (_, _) => OpenManagedWindow<CoopPermissionManagementWindow>(
            (session, authorized) => new(_api, session, authorized, _viewToken));
        Fill(null);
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
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (Current(session, ct)) SetStatus("暂时无法刷新房间权限与设置。");
        }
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
        var room = new CoopRoomSettingsApi.Room(_name.Text.Trim(), mode, assistAfter, _timeZoneOffset);
        if (!room.IsValid)
        {
            SetStatus("请输入 1 到 60 个字符的有效房间名称。");
            _name.Focus();
            return;
        }
        _write = WriteAsync(session, room, _viewToken);
    }

    private void Delete()
    {
        if (IsSaving || !_read.IsCompleted || _settings is not { CanManage: true, Room: { } } ||
            _session is not { } session || !Current(session, _viewToken) || Window.GetWindow(this) is not { } owner) return;
        if (MessageBox.Show(owner, "删除后，角色下次上线时会进入公共房间。确定删除私人房间吗？", "删除私人房间",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK ||
            !Current(session, _viewToken) || _settings is not { CanManage: true, Room: not null }) return;
        _write = WriteAsync(session, null, _viewToken);
    }

    private async Task WriteAsync(object session, CoopRoomSettingsApi.Room? room, CancellationToken ct)
    {
        SetFormEnabled(false);
        SetStatus(room == null ? "正在删除…" : "正在保存…");
        try
        {
            var settings = room == null ? await _api.DeleteAsync(session, ct) : await _api.SaveAsync(session, room, ct);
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
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (Current(session, ct)) SetStatus("未确认房间设置已更新，请刷新后重试。");
        }
        finally { SetFormEnabled(_settings?.CanManage == true); }
    }

    private bool Current(object session, CancellationToken ct) => !ct.IsCancellationRequested &&
        ReferenceEquals(_session, session) && ReferenceEquals(RemoteLink.CoopOwnerSession, session);

    private void OpenManagedWindow<T>(Func<object, Func<bool>, T> create) where T : CoopAdminWindow
    {
        if (AdminSession is not { } session || Window.GetWindow(this) is not { } owner) return;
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
        _settings = settings;
        bool manageAll = settings?.CanManageAll == true;
        _manageAll.Visibility = _manageFreezes.Visibility = _managePermissions.Visibility =
            manageAll ? Visibility.Visible : Visibility.Collapsed;
        if (!manageAll) CloseManagedWindow();
        if (reset || settings?.CanManage != true || !_dirty && old != settings) Fill(settings?.Room);
        SetFormEnabled(settings?.CanManage == true);
        if (old != settings) Changed?.Invoke(settings);
    }

    private void Fill(CoopRoomSettingsApi.Room? room)
    {
        _loadingForm = true;
        _name.Text = room?.Name ?? "";
        _mode.SelectedIndex = room?.Mode == "assist" ? 0 : 1;
        _assistAfter.Text = room?.AssistAfter ?? "";
        _timeZoneOffset = room?.TimeZoneOffsetMinutes ?? BeijingOffset;
        var offset = TimeSpan.FromMinutes(Math.Abs(_timeZoneOffset));
        string zone = _timeZoneOffset == BeijingOffset ? "北京时间" : $"UTC{(_timeZoneOffset < 0 ? "-" : "+")}{offset:hh\\:mm}";
        _timeLabel.Content = $"每天开始协助的时间（{zone}，可空）";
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
        _save.IsEnabled = _delete.IsEnabled = _name.IsEnabled = _mode.IsEnabled = _assistAfter.IsEnabled = enabled;

    private void SetStatus(string text)
    {
        _status.Text = text;
        _status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static FrameworkElement Field(string label, Control control, Label? caption = null)
    {
        var row = new WrapPanel { Margin = new(0, 0, 0, 8) };
        caption ??= new Label();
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
