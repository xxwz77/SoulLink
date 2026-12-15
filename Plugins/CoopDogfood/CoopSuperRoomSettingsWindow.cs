using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using SoulLink.Views;
using Room = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.Room;
using ManagedRoom = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.ManagedRoom;
using RoomOwner = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.RoomOwner;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopSuperRoomSettingsWindow : CoopAdminWindow
{
    private const int MaxMembers = 32;
    private static readonly StringComparer AccountIds = StringComparer.OrdinalIgnoreCase;
    private sealed record Row(ManagedRoom Room, string Label);
    private readonly ListBox _rooms = new() { DisplayMemberPath = nameof(Row.Label) };
    private readonly TextBox _name = new() { MaxLength = 120 };
    private readonly ComboBox _owner = new() { DisplayMemberPath = nameof(RoomOwner.Name), SelectedValuePath = nameof(RoomOwner.Id) };
    private readonly ListBox _members = new() { SelectionMode = SelectionMode.Multiple, MaxHeight = 205, MinHeight = 42 };
    private readonly TextBlock _membersInfo = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
    private readonly ComboBox _mode = new() { ItemsSource = new[] { "协助模式", "优先模式" } };
    private readonly TextBox _assist = new() { MaxLength = 5 };
    private readonly TextBox _offset = new() { MaxLength = 6 };
    private readonly Button _refresh = Button("刷新");
    private readonly Button _create = Button("新建房间");
    private readonly Button _save = Button("保存房间", "PrimaryButton");
    private readonly Button _delete = Button("删除房间");
    private readonly FrameworkElement _membersField;
    private bool _loadedRooms;
    private bool _supportsMembers;
    private bool _editing;
    private ManagedRoom? _current;
    private ManagedRoom[] _allRooms = [];
    private RoomOwner[] _owners = [];
    private RoomOwner[] _available = [];

    internal CoopSuperRoomSettingsWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized, CancellationToken viewToken)
        : base(api, session, authorized, viewToken, "管理所有私人房间", 900, 670)
    {
        _rooms.SetResourceReference(StyleProperty, "GlassListBox");
        _members.SetResourceReference(StyleProperty, "GlassListBox");
        _members.ItemTemplate = MemberTemplate();
        _membersInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        foreach (var input in new[] { _name, _assist, _offset })
            input.SetResourceReference(StyleProperty, "GlassTextBox");
        AutomationProperties.SetName(_rooms, "所有私人房间");
        AutomationProperties.SetHelpText(_members, "单击或按空格选中成员，可选多位。");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 4), Children = { _create, _refresh } };
        DockPanel.SetDock(actions, Dock.Top);
        grid.Children.Add(Card(new DockPanel { Children = { actions, _rooms } }));

        var form = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        form.Children.Add(Field("房间名称", _name));
        form.Children.Add(Field("房主账号", _owner));
        _membersField = Field("房间成员（可多选）", _members);
        form.Children.Add(_membersField);
        form.Children.Add(_membersInfo);
        form.Children.Add(Field("匹配模式", _mode));
        form.Children.Add(Field("每天开始协助的时间（HH:mm，可空）", _assist));
        form.Children.Add(Field("时区（例如 +08:00）", _offset));
        var fields = new ScrollViewer
        {
            Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false
        };
        // Keep the buttons after the fields in tab order, outside both scroll areas.
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(new WrapPanel { Children = { _save, _delete } });
        Status.Margin = new Thickness(0);
        footer.Children.Add(Status);
        var pane = new Grid();
        pane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(footer, 1);
        pane.Children.Add(fields);
        pane.Children.Add(footer);
        var editor = Card(pane);
        Grid.SetColumn(editor, 2);
        grid.Children.Add(editor);
        SetBody(grid);

        _rooms.SelectionChanged += (_, _) => { if (!_editing) Edit((_rooms.SelectedItem as Row)?.Room); };
        _create.Click += (_, _) =>
        {
            if (_rooms.SelectedItem != null) _rooms.SelectedItem = null;
            else Edit(null);
            _name.Focus();
        };
        _refresh.Click += (_, _) => Refresh(_current?.Id);
        _save.Click += (_, _) => Save();
        _delete.Click += (_, _) => Delete();
        _name.TextChanged += (_, _) => UpdateControls();
        _assist.TextChanged += (_, _) => UpdateControls();
        _offset.TextChanged += (_, _) => UpdateControls();
        _owner.SelectionChanged += (_, _) => { if (!_editing) UpdateMemberChoices(SelectedMemberIds()); };
        _members.SelectionChanged += (_, _) => UpdateControls();
        _mode.SelectionChanged += (_, _) => UpdateControls();
        Edit(null);
        Loaded += FirstLoad;
    }

    private void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        Refresh(null);
    }

    private void Refresh(string? selected) => Run(() => RefreshAsync(selected), "正在读取私人房间…");

    private async Task RefreshAsync(string? selected, string? createdOwner = null)
    {
        var snapshot = await Api.ReadAllAsync(Session, Token);
        if (!Current()) return;
        _allRooms = snapshot.Rooms;
        _supportsMembers = snapshot.SupportsMembers;
        // Older relays listed every enabled account, including accounts without co-op permission.
        _owners = _supportsMembers ? snapshot.Owners : [];
        _loadedRooms = true;
        var names = _owners.ToDictionary(owner => owner.Id, owner => owner.Name, AccountIds);
        var rows = _allRooms.Select(room =>
        {
            if (!_supportsMembers) return new Row(room, room.Name);
            string owner = room.OwnerId is { } id && names.TryGetValue(id, out var name) ? name : "房主无联机权限";
            int members = room.MemberIds?.Count(names.ContainsKey) ?? 0;
            return new Row(room, members == 0 ? $"{room.Name} · {owner}" : $"{room.Name} · {owner} · {members + 1} 人");
        }).OrderBy(row => row.Room.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _editing = true;
        _rooms.ItemsSource = rows;
        _rooms.SelectedItem = selected != null ? rows.FirstOrDefault(row => AccountIds.Equals(row.Room.Id, selected)) :
            createdOwner != null ? rows.FirstOrDefault(row => AccountIds.Equals(row.Room.OwnerId, createdOwner)) : rows.FirstOrDefault();
        Edit((_rooms.SelectedItem as Row)?.Room);
        Status.Text = rows.Length == 0 ? "暂无私人房间。" : $"共 {rows.Length} 个私人房间。";
    }

    private void Edit(ManagedRoom? room)
    {
        _editing = true;
        _current = room;
        var assigned = _allRooms.Where(other => !AccountIds.Equals(other.Id, room?.Id))
            .SelectMany(other => (other.MemberIds ?? []).Append(other.OwnerId).OfType<string>()).ToHashSet(AccountIds);
        _available = _owners.Where(owner => !assigned.Contains(owner.Id))
            .OrderBy(owner => owner.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _owner.ItemsSource = _available;
        _owner.SelectedItem = _available.FirstOrDefault(owner => AccountIds.Equals(owner.Id, room?.OwnerId));
        UpdateMemberChoices((room?.MemberIds ?? []).ToHashSet(AccountIds));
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

    private HashSet<string> SelectedMemberIds() => _members.SelectedItems.Cast<RoomOwner>().Select(member => member.Id).ToHashSet(AccountIds);

    private void UpdateMemberChoices(HashSet<string> selected)
    {
        bool editing = _editing;
        _editing = true;
        string? ownerId = _owner.SelectedValue as string;
        // Keep the server-confirmed members first, in the existing name order.
        // A draft checkbox change must not move the item under the pointer.
        var saved = (_current?.MemberIds ?? []).ToHashSet(AccountIds);
        var choices = _available.Where(entry => !AccountIds.Equals(entry.Id, ownerId))
            .OrderByDescending(entry => saved.Contains(entry.Id)).ToArray();
        _members.UnselectAll();
        _members.ItemsSource = choices;
        foreach (RoomOwner entry in _members.Items)
            if (selected.Contains(entry.Id)) _members.SelectedItems.Add(entry);
        if (choices.Length > 0) _members.ScrollIntoView(choices[0]);
        _editing = editing;
        UpdateControls();
    }

    private bool Draft(out string? owner, out string[]? members, out Room? room)
    {
        owner = _owner.SelectedValue as string;
        room = null;
        members = null;
        if (owner == null || _mode.SelectedIndex < 0) return false;
        if (_supportsMembers)
        {
            var selected = SelectedMemberIds();
            if (selected.Count > MaxMembers) return false;
            var old = _current?.MemberIds;
            if (_current == null || !AccountIds.Equals(owner, _current.OwnerId) ||
                !selected.SetEquals((old ?? []).Intersect(_available.Select(item => item.Id), AccountIds)))
                members = selected.Order(AccountIds).ToArray();
        }
        bool priority = _mode.SelectedIndex == 1;
        string? time = priority && _assist.Text.Trim() is { Length: > 0 } value ? value : null;
        int offset = _current?.TimeZoneOffsetMinutes ?? 480;
        if (priority && !Room.TryOffset(_offset.Text.Trim(), out offset)) return false;
        room = new Room(_name.Text.Trim(), priority ? "priority" : "assist", time, offset);
        return room.IsValid &&
            (_current is not { } current || !AccountIds.Equals(owner, current.OwnerId) || members != null || room != current.Settings);
    }

    protected override void UpdateControls()
    {
        if (_editing) return;
        _refresh.IsEnabled = !IsBusy && Current();
        bool edit = _refresh.IsEnabled && _loadedRooms;
        _rooms.IsEnabled = edit;
        bool canEdit = edit && _supportsMembers;
        _create.IsEnabled = _name.IsEnabled = _owner.IsEnabled = _mode.IsEnabled = canEdit;
        _members.IsEnabled = edit && _supportsMembers;
        _membersField.Visibility = _supportsMembers ? Visibility.Visible : Visibility.Collapsed;
        _assist.IsEnabled = _offset.IsEnabled = canEdit && _mode.SelectedIndex == 1;
        _save.IsEnabled = canEdit && Draft(out _, out _, out _);
        _delete.IsEnabled = edit && _current != null;
        int count = _members.SelectedItems.Count;
        _membersInfo.Text = !_loadedRooms ? "" :
            !_supportsMembers ? "联机后台尚未提供有联机权限的账号列表，暂时无法编辑房间成员。" :
            _available.Length == 0 ? "当前没有可分配到此房间的联机账号。" :
            count > MaxMembers ? $"最多可选 {MaxMembers} 位成员，请减少所选账号。" :
            $"已选 {count} 位成员，最多 {MaxMembers} 位。";
    }

    private void Save()
    {
        if (IsBusy || !Current() || !Draft(out var owner, out var members, out var room)) return;
        string? id = _current?.Id;
        int unavailable = _current?.MemberIds?.Except(_available.Select(entry => entry.Id), AccountIds).Count() ?? 0;
        if (members != null && unavailable != 0 && !ThemedMessage.Confirm(this, "保存成员名单",
            $"该房间有 {unavailable} 位已无联机权限的成员。保存新的名单会移除这些成员。")) return;
        if (!Current() || _current?.Id != id) return;
        Run(async () =>
        {
            await Api.SaveManagedRoomAsync(Session, id, owner!, members, room!, Token);
            await RefreshAsync(id, id == null ? owner : null);
            if (Current()) Status.Text = id == null ? "已创建私人房间。" : "已保存私人房间。";
        }, "正在保存私人房间…", writing: true);
    }

    private void Delete()
    {
        if (IsBusy || !Current() || _current is not { } room || !ThemedMessage.Confirm(this, "删除私人房间",
            $"删除「{room.Name}」？该房间的账号下次上线时会进入公共房间。", danger: true) ||
            !Current() || _current?.Id != room.Id) return;
        Run(async () =>
        {
            await Api.DeleteManagedRoomAsync(Session, room.Id, Token);
            await RefreshAsync(null);
            if (Current()) Status.Text = "已删除私人房间。";
        }, "正在删除私人房间…", writing: true);
    }

    protected override string ConflictMessage => "所选账号已加入其他私人房间，或房间状态已改变。请刷新后再试。";

    private static DataTemplate MemberTemplate()
    {
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetValue(FocusableProperty, false);
        check.SetValue(IsHitTestVisibleProperty, false);
        check.SetValue(Control.IsTabStopProperty, false);
        check.SetBinding(ContentControl.ContentProperty, new Binding(nameof(RoomOwner.Name)));
        check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(ListBoxItem.IsSelected))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ListBoxItem), 1),
            Mode = BindingMode.OneWay
        });
        return new DataTemplate { VisualTree = check };
    }
}
