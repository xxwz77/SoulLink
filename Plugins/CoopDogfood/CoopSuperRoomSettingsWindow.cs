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
using Room = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.Room;
using ManagedRoom = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.ManagedRoom;
using RoomOwner = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.RoomOwner;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopSuperRoomSettingsWindow : Window
{
    private sealed record Row(ManagedRoom Room, string Label);

    private readonly CoopRoomSettingsApi _api;
    private readonly object _session;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _token;
    private readonly Func<bool> _authorized;
    private readonly ListBox _rooms = new() { DisplayMemberPath = nameof(Row.Label) };
    private readonly TextBox _name = new() { MaxLength = 120 };
    private readonly ComboBox _owner = new() { DisplayMemberPath = nameof(RoomOwner.Name), SelectedValuePath = nameof(RoomOwner.Id) };
    private readonly ComboBox _mode = new() { ItemsSource = new[] { "协助模式", "优先模式" } };
    private readonly TextBox _assist = new() { MaxLength = 5 };
    private readonly TextBox _offset = new() { MaxLength = 6 };
    private readonly Button _refresh = Button("刷新");
    private readonly Button _create = Button("新建房间");
    private readonly Button _save = Button("保存");
    private readonly Button _delete = Button("删除");
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    private bool _busy;
    private bool _loadedRooms;
    private bool _editing;
    private ManagedRoom? _current;
    private ManagedRoom[] _allRooms = [];
    private RoomOwner[] _owners = [];
    internal Task Pending { get; private set; } = Task.CompletedTask;
    internal bool IsWriting { get; private set; }

    internal CoopSuperRoomSettingsWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized, CancellationToken viewToken)
    {
        (_api, _session, _authorized) = (api, session, authorized);
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(viewToken);
        _token = _lifetime.Token;
        Title = "管理所有私人房间";
        Width = 1000;
        Height = 640;
        MinWidth = 720;
        MinHeight = 440;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBackground");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        _rooms.SetResourceReference(StyleProperty, "GlassListBox");
        foreach (var input in new[] { _name, _assist, _offset })
            input.SetResourceReference(StyleProperty, "GlassTextBox");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_rooms, "所有私人房间");

        var grid = new Grid { Margin = new Thickness(22) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var list = new DockPanel();
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8), Children = { _create, _refresh } };
        DockPanel.SetDock(actions, Dock.Top);
        list.Children.Add(actions);
        list.Children.Add(_rooms);
        grid.Children.Add(list);
        var form = new StackPanel();
        form.Children.Add(Field("房间名称", _name));
        form.Children.Add(Field("房间归属账号", _owner));
        form.Children.Add(Field("匹配模式", _mode));
        form.Children.Add(Field("每天开始协助的时间（HH:mm，可空）", _assist));
        form.Children.Add(Field("时区（例如 +08:00）", _offset));
        form.Children.Add(new WrapPanel { Children = { _save, _delete } });
        form.Children.Add(_status);
        var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(scroll, 2);
        grid.Children.Add(scroll);
        Content = grid;

        _rooms.SelectionChanged += (_, _) => { if (!_editing) Edit((_rooms.SelectedItem as Row)?.Room); };
        _create.Click += (_, _) => { _rooms.SelectedItem = null; Edit(null); _name.Focus(); };
        _refresh.Click += (_, _) => Run(() => RefreshAsync(_current?.Id), writing: false);
        _save.Click += (_, _) => Save();
        _delete.Click += (_, _) => Delete();
        _name.TextChanged += (_, _) => UpdateControls();
        _assist.TextChanged += (_, _) => UpdateControls();
        _offset.TextChanged += (_, _) => UpdateControls();
        _owner.SelectionChanged += (_, _) => UpdateControls();
        _mode.SelectionChanged += (_, _) => UpdateControls();
        Edit(null);
        Loaded += FirstLoad;
    }

    private void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        Run(() => RefreshAsync(null), writing: false);
    }

    private bool Current() => !_token.IsCancellationRequested && _authorized() &&
        ReferenceEquals(RemoteLink.CoopOwnerSession, _session);

    private async Task RefreshAsync(string? selected)
    {
        var snapshot = await _api.ReadAllAsync(_session, _token);
        if (!Current()) return;
        (_allRooms, _owners) = snapshot;
        _loadedRooms = true;
        var names = _owners.ToDictionary(owner => owner.Id, owner => owner.Name, StringComparer.OrdinalIgnoreCase);
        var rows = _allRooms.Select(room => new Row(room,
            $"{room.Name} · {(room.OwnerId is { } owner && names.TryGetValue(owner, out var name) ? name : "账号已停用或不存在")}"))
            .OrderBy(row => row.Room.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _editing = true;
        _rooms.ItemsSource = rows;
        _rooms.SelectedItem = rows.FirstOrDefault(row => row.Room.Id == selected);
        Edit((_rooms.SelectedItem as Row)?.Room);
        _status.Text = rows.Length == 0 ? "暂无私人房间。" : $"共 {rows.Length} 个私人房间。";
    }

    private void Edit(ManagedRoom? room)
    {
        _editing = true;
        _current = room;
        var assigned = _allRooms.Where(other => other.Id != room?.Id).Select(other => other.OwnerId).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var available = _owners.Where(owner => !assigned.Contains(owner.Id)).OrderBy(owner => owner.Name).ToArray();
        _owner.ItemsSource = available;
        _owner.SelectedValue = room?.OwnerId;
        _name.Text = room?.Name ?? "";
        _mode.SelectedIndex = room?.Mode == "assist" ? 0 : 1;
        _assist.Text = room?.AssistAfter ?? "";
        int offset = room?.TimeZoneOffsetMinutes ?? 480;
        var zone = TimeSpan.FromMinutes(Math.Abs(offset));
        _offset.Text = (offset < 0 ? "-" : "+") + zone.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        _save.Content = room == null ? "创建房间" : "保存房间";
        _editing = false;
        UpdateControls();
    }

    private bool Draft(out string? owner, out Room? room)
    {
        owner = _owner.SelectedValue as string;
        room = null;
        if (owner == null || _mode.SelectedIndex < 0) return false;
        bool priority = _mode.SelectedIndex == 1;
        string? time = priority && _assist.Text.Trim() is { Length: > 0 } value ? value : null;
        int offset = _current?.TimeZoneOffsetMinutes ?? 480;
        if (priority && !TryOffset(_offset.Text.Trim(), out offset)) return false;
        room = new Room(_name.Text.Trim(), priority ? "priority" : "assist", time, offset);
        return room.Name.Length <= 60 && room.IsValid &&
            (_current is not { } current || owner != current.OwnerId || room != current.Settings);
    }

    private static bool TryOffset(string text, out int minutes)
    {
        minutes = 0;
        if (text.Length != 6 || text[0] is not ('+' or '-') ||
            !TimeSpan.TryParseExact(text.AsSpan(1), @"hh\:mm", CultureInfo.InvariantCulture, out var time))
            return false;
        minutes = (int)time.TotalMinutes * (text[0] == '-' ? -1 : 1);
        return minutes is >= -720 and <= 840;
    }

    private void UpdateControls()
    {
        if (_editing) return;
        _refresh.IsEnabled = !_busy && Current();
        bool edit = _refresh.IsEnabled && _loadedRooms;
        _create.IsEnabled = _rooms.IsEnabled = _name.IsEnabled = _owner.IsEnabled = _mode.IsEnabled = edit;
        _assist.IsEnabled = _offset.IsEnabled = edit && _mode.SelectedIndex == 1;
        _save.IsEnabled = edit && Draft(out _, out _);
        _delete.IsEnabled = edit && _current != null;
    }

    private void Save()
    {
        if (!Draft(out var owner, out var room)) return;
        string? id = _current?.Id;
        Run(async () =>
        {
            await _api.SaveManagedRoomAsync(_session, id, owner!, room!, _token);
            await RefreshAsync(id);
            if (Current()) _status.Text = id == null ? "已创建私人房间。" : "已保存私人房间。";
        }, writing: true);
    }

    private void Delete()
    {
        if (_current is not { } room || MessageBox.Show(this, $"删除私人房间「{room.Name}」？",
            "删除私人房间", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        Run(async () =>
        {
            await _api.DeleteManagedRoomAsync(_session, room.Id, _token);
            await RefreshAsync(null);
            if (Current()) _status.Text = "已删除私人房间。";
        }, writing: true);
    }

    private void Run(Func<Task> action, bool writing)
    {
        if (_busy || !Current()) return;
        _busy = true;
        IsWriting = writing;
        UpdateControls();
        _status.Text = writing ? "正在提交房间设置…" : "正在读取私人房间…";
        Pending = CompleteAsync(action);
    }

    private async Task CompleteAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            if (Current()) Close();
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            if (Current()) _status.Text = "此账号已关联其他私人房间，或房间状态已改变。请刷新后再试。";
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (Current()) _status.Text = "暂时无法核对房间操作结果，请刷新后再试。";
        }
        finally
        {
            _busy = IsWriting = false;
            if (Current()) UpdateControls();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();
        _ = Pending.ContinueWith((_, state) => ((CancellationTokenSource)state!).Dispose(), _lifetime,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        base.OnClosed(e);
    }

    private static Button Button(string text)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        return button;
    }

    private static FrameworkElement Field(string text, Control control) =>
        new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 10),
            Children = { new Label { Content = text, Target = control, Padding = new Thickness(0, 0, 0, 4) }, control }
        };
}
