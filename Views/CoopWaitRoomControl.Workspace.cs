using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl
{
    private sealed record SessionTab(string Label, string AccountId);
    private const int RoomPage = 0, SchedulePage = 1, RidesPage = 2, LogPage = 3, RolesPage = 4, DebugPage = 5, RoomSettingsPage = 6;
    private const string RoomSettingsTitle = "房间管理";
    private static readonly ControlTemplate RoomMembersTemplate = new(typeof(ListBox))
    {
        VisualTree = new FrameworkElementFactory(typeof(ItemsPresenter))
    };
    private readonly ObservableCollection<string> _sectionItems = ["状态与联机控制", "狗粮排程", "发车记录", "日志", "角色与配置组", "占位调试"];
    private readonly ListBox _sessionTabs = new() { DisplayMemberPath = nameof(SessionTab.Label), IsTabStop = true };
    private readonly ListBox _sections = new() { IsTabStop = true };
    private readonly ContentControl _workspace = new();
    private StackPanel _launchSpacing = null!;
    private readonly TextBlock _serviceStatus = Text("", "TextSecondary");
    private readonly TextBlock _roleSummary = Text("", "TextPrimary");
    private readonly TextBlock _bindingHint = Text("", "TextSecondary");
    private readonly TextBlock _roleDetails = Text("", "TextPrimary");
    private readonly ComboBox _bindingChoice = new() { MinWidth = 180, MaxWidth = 260 };
    private readonly Button _keepBinding = new() { Content = "绑定此角色" };
    private readonly Button _offlineBindingChoice = new() { Content = "下线所选角色" };
    private readonly TextBlock _currentRole = Text("", "TextSecondary");
    private readonly TextBlock _defaultRoom = Text("公共房间", "TextSecondary");
    private readonly TextBlock _maintenanceNotice = Text("", "TextPrimary");
    private readonly TextBlock _onlineSummary = Text("", "TextSecondary");
    private readonly TextBlock _stageSummary = Text("", "TextSecondary");
    private readonly TextBlock _launchSummary = Text("", "TextSecondary");
    private readonly TextBlock _dogfoodSummary = Text("", "TextSecondary");
    private readonly TextBlock _bgiSummary = Text("", "TextSecondary");
    private readonly TextBlock _planHint = Text("", "TextSecondary");
    private readonly StackPanel _departure = new() { Margin = new(0, 6, 0, 4) };
    private readonly TextBlock _departureLabel = Text("发车前游戏处理", "TextPrimary");
    private readonly ComboBox _departureMode = new()
    {
        ItemsSource = new[] { "保持当前状态", "智能恢复主界面（推荐）", "发车前关闭原神" },
        MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 4, 0, 4)
    };
    private readonly CheckBox _restartMenu = new() { Content = "菜单无法关闭时允许重启原神", Margin = new(0, 4, 0, 4) };
    private readonly CheckBox _retryStartup = new() { Content = "确认启动准备失败后再试一次（允许重启原神）", Margin = new(0, 4, 0, 4) };
    private readonly CheckBox _restartGuest = new() { Content = "小号占位发车前重启原神", Margin = new(0, 4, 0, 4) };
    private readonly TextBlock _restartGuestHint = Text("", "TextSecondary");
    private readonly TextBlock _engineState = Text("", "TextSecondary");
    private bool _readingDeparture;
    private readonly TextBlock _closeGameSettingStatus = Text("", "TextSecondary");
    private readonly Plugins.CoopDogfood.CoopAlternateScheduleControl _alternateSchedule;
    private readonly ComboBox _logFilter = new() { ItemsSource = new[] { "全部日志", "只看发车日志", "只看轻量执行器", "旧版单人调试（类型未记录）" }, SelectedIndex = 0, Margin = new(10,0,0,8) };
    private bool PotLogSelected => _showPots && _potSections.SelectedIndex == 4;
    private bool ViewingLog => _showPots ? PotLogSelected : _sections.SelectedIndex == LogPage;
    private readonly TextBlock _activityItems = Text("", "TextSecondary");
    private FrameworkElement[] _workspaces = [];
    private DateTimeOffset? _lastRoomSuccess;
    private string? _roomFailure;
    private bool _roomRefreshing;
    private bool _changingBinding;
    private bool _trackingSchedule;
    private int _scheduleRefreshPosted;
    private Task _readEvents = Task.CompletedTask;
    private string? SelectedAccountId => (_sessionTabs.SelectedItem as SessionTab)?.AccountId;
    private CoopWaitRoomSeat[] _sessionRoles = [];
    private bool BindingConflict => SelectedAccountId != null && _sessionRoles.Length > 1;
    private CoopWaitRoomSeat? BoundRole => SelectedAccountId != null && _sessionRoles.Length == 1 ? _sessionRoles[0] : null;
    private bool CanAddRole => SelectedAccountId != null && _sessionRoles.Length == 0;

    private FrameworkElement BuildWorkspace(WrapPanel actions)
    {
        SetResourceReference(ForegroundProperty, "TextPrimary");
        foreach (var element in new Control[] { _roleEditor, _account, _group, _bindingChoice, _role, _nickname, _uid })
            element.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_serviceStatus, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_sessionTabs, "Windows 会话");
        AutomationProperties.SetName(_sections, "联机狗粮功能");
        _sections.ItemsSource = _sectionItems;
        _roomSettings.Changed += UpdateRoomSettings;
        _sessionTabs.SetResourceReference(StyleProperty, "GlassListBox");
        _sections.SetResourceReference(StyleProperty, "GlassListBox");
        KeyboardNavigation.SetTabNavigation(_sessionTabs, KeyboardNavigationMode.Once);
        KeyboardNavigation.SetTabNavigation(_sections, KeyboardNavigationMode.Once);
        _sessionTabs.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel)));
        _sessionTabs.SelectionChanged += (_, _) => SwitchSession();

        var roleHeader = new StackPanel();
        var identity = new WrapPanel();
        var sessionTitle = Text("Windows 会话", "TextSecondary");
        sessionTitle.VerticalAlignment = VerticalAlignment.Center;
        sessionTitle.Margin = new(0, 0, 12, 0);
        identity.Children.Add(sessionTitle);
        _sessionTabs.VerticalAlignment = VerticalAlignment.Center;
        identity.Children.Add(_sessionTabs);
        var role = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0) };
        _roleSummary.VerticalAlignment = VerticalAlignment.Center;
        _roleSummary.Margin = new Thickness(0, 3, 8, 3);
        _roleSummary.MaxWidth = 245;
        _roleSummary.TextWrapping = TextWrapping.NoWrap;
        _roleSummary.TextTrimming = TextTrimming.CharacterEllipsis;
        role.Children.Add(_roleSummary);
        role.Children.Add(_edit);
        _bindingChoice.VerticalAlignment = VerticalAlignment.Center;
        _bindingChoice.Margin = new Thickness(0, 3, 6, 3);
        var choiceLabel = new FrameworkElementFactory(typeof(TextBlock));
        choiceLabel.SetBinding(TextBlock.TextProperty, new Binding(nameof(CoopWaitRoomSeat.Label)));
        choiceLabel.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        choiceLabel.SetValue(FrameworkElement.MaxWidthProperty, 225.0);
        _bindingChoice.ItemTemplate = new DataTemplate { VisualTree = choiceLabel };
        role.Children.Add(_bindingChoice);
        foreach (var button in new[] { _keepBinding, _offlineBindingChoice })
        {
            button.SetResourceReference(StyleProperty, "GhostButton");
            button.Padding = new Thickness(9, 3, 9, 3);
            button.Margin = new Thickness(0, 3, 6, 3);
            role.Children.Add(button);
        }
        _bindingChoice.SelectionChanged += (_, _) => RenderRoleHeader();
        _keepBinding.Click += (_, _) => KeepSessionRole();
        _offlineBindingChoice.Click += (_, _) => OfflineBindingChoice();
        identity.Children.Add(role);
        roleHeader.Children.Add(identity);
        _maintenanceNotice.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_maintenanceNotice, AutomationLiveSetting.Polite);
        roleHeader.Children.Add(_maintenanceNotice);
        roleHeader.Children.Add(_bindingHint);
        roleHeader.Children.Add(_status);
        _launchSpacing = BuildLaunchSpacing();
        _potSections.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel)));
        roleHeader.Children.Add(_potSections);

        var logRefresh = new Button { Content = "刷新日志", HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 0, 8) };
        logRefresh.SetResourceReference(StyleProperty, "GhostButton");
        logRefresh.Click += (_, _) => RefreshEvents();
        AutomationProperties.SetName(_logFilter, "筛选本会话日志");
        _logFilter.SelectionChanged += (_, _) => RefreshEvents();
        var logActions = new WrapPanel { Children = { logRefresh, _logFilter } };
        AutomationProperties.SetName(_departureMode, "发车前游戏处理");
        foreach (UIElement child in new UIElement[] { _departureLabel, _departureMode, _restartMenu, _retryStartup, _engineState })
            _departure.Children.Add(child);
        _departureMode.SelectionChanged += (_, _) => SaveDepartureGameSetting();
        _restartMenu.Click += (_, _) => SaveDepartureGameSetting();
        _retryStartup.Click += (_, _) => SaveDepartureGameSetting();
        _restartGuest.Click += (_, _) => SaveGuestRestart();
        AutomationProperties.SetLiveSetting(_closeGameSettingStatus, AutomationLiveSetting.Polite);
        _workspaces = [
            BuildRoomWorkspace(actions),
            Section("狗粮排程", _planHint, _departure, _restartGuest, _restartGuestHint, _closeGameSettingStatus, _mainRoleWindow,
                _manualHostTask, _schedule, _alternateSchedule),
            BuildRideWorkspace(),
            Section("本会话日志", logActions, _activityItems),
            Section("角色与配置组", _roleDetails, _roleEditor),
            Section("小号占位调试", _seatInfo, _scheduleGamePicker, _seatDebug),
            Section("私人房间", _roomSettings)
        ];
        _potWorkspace = BuildPotWorkspace();
        _sections.SelectionChanged += (_, _) => OpenSection();
        _sections.SelectedIndex = RoomPage;

        var layout = new Grid();
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var heading = Card(roleHeader, new Thickness(0, 0, 0, 12));
        heading.Padding = new(16, 6, 16, 6);
        // The host caches the visible glass outlines. Changing a tab can move every card
        // without resizing the host or scrolling its content.
        heading.SizeChanged += (_, _) => RefreshWorkspaceGlass();
        Grid.SetColumnSpan(heading, 2);
        layout.Children.Add(heading);
        var navigation = Card(_sections, new Thickness(0, 0, 16, 0));
        navigation.Width = 170;
        navigation.Padding = new(5);
        navigation.VerticalAlignment = VerticalAlignment.Top;
        navigation.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = _sections });
        Grid.SetRow(navigation, 1);
        layout.Children.Add(navigation);
        Grid.SetRow(_workspace, 1);
        Grid.SetColumn(_workspace, 1);
        _workspace.VerticalContentAlignment = VerticalAlignment.Stretch;
        _workspace.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        layout.Children.Add(_workspace);
        return layout;
    }

    private void RefreshWorkspaceGlass()
    {
        if (IsVisible && Window.GetWindow(this) is MainWindow window)
            window.RefreshGlassAppearance();
    }

    private void ShowWorkspace(FrameworkElement content)
    {
        if (ReferenceEquals(_workspace.Content, content)) return;
        _workspace.Content = content;
        RefreshWorkspaceGlass();
    }

    private void UpdateRoomSettings(CoopRoomSettingsApi.Settings? settings)
    {
        SetPotAdministration(settings?.CanManageAll == true);
        _maintenanceNotice.Text = settings?.Maintenance?.Notice ?? "";
        _maintenanceNotice.Visibility = _maintenanceNotice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var panel in _routePanels.Values) panel.SetMaintenance(_roomSettings.MaintenanceActive);
        if (_roomSettings.MaintenanceActive) _online.IsEnabled = _depart.IsEnabled = false;
        _defaultRoom.Text = settings?.Room?.Name ?? "公共房间";
        _defaultRoom.ToolTip = "默认上线房间";
        RenderMemberList();
        if (settings is { CanManage: true } or { CanManageAll: true })
        {
            if (_sectionItems.Count == RoomSettingsPage) _sectionItems.Add(RoomSettingsTitle);
        }
        else if (_sectionItems.Count > RoomSettingsPage)
        {
            if (_sections.SelectedIndex == RoomSettingsPage) _sections.SelectedIndex = RoomPage;
            _sectionItems.RemoveAt(RoomSettingsPage);
        }
    }

    private static FrameworkElement Section(params object[] items) =>
        Card(new ScrollViewer { Content = SectionContent(items), VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, new Thickness());

    private static StackPanel SectionContent(params object[] items)
    {
        var panel = new StackPanel();
        foreach (var item in items)
        {
            if (item is FrameworkElement visual) panel.Children.Add(visual);
            else if (item is string title)
            {
                var heading = Text(title, "TextPrimary");
                heading.FontWeight = FontWeights.SemiBold;
                heading.FontSize = 17;
                heading.Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 16, 0, 8);
                panel.Children.Add(heading);
            }
        }
        return panel;
    }

    private Grid BuildRoomWorkspace(WrapPanel actions)
    {
        _defaultRoom.FontSize = 16;
        _defaultRoom.FontWeight = FontWeights.SemiBold;
        _defaultRoom.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        _online.SetResourceReference(StyleProperty, "PrimaryButton");
        _depart.SetResourceReference(StyleProperty, "PrimaryButton");
        actions.Children.Remove(_refresh);
        var schedule = new Button { Content = "狗粮排程", VerticalAlignment = VerticalAlignment.Center };
        schedule.SetResourceReference(StyleProperty, "GhostButton");
        schedule.Click += (_, _) => _sections.SelectedIndex = SchedulePage;

        var header = new DockPanel();
        var badge = new Image { VerticalAlignment = VerticalAlignment.Center };
        badge.SetResourceReference(StyleProperty, "ThemeBadgeImage");
        header.Children.Add(badge);
        header.Children.Add(_defaultRoom);
        var role = new DockPanel { Margin = new(0, 6, 0, 6) };
        DockPanel.SetDock(actions, Dock.Right);
        actions.MaxWidth = 370;
        actions.Margin = new(8, 0, 0, 0);
        role.Children.Add(actions);
        role.Children.Add(SectionContent(_currentRole, _onlineSummary));
        var line = new DockPanel { Margin = new(0, 6, 0, 0) };
        DockPanel.SetDock(schedule, Dock.Right);
        line.Children.Add(schedule);
        line.Children.Add(_bgiSummary);
        var settings = new Expander
        {
            Header = "发车与入场 · 错峰启动",
            Content = SectionContent(_stageSummary, _launchSummary, _launchSpacing),
            Margin = new(0, 6, 0, 0)
        };
        settings.SetResourceReference(StyleProperty, "DesktopExpander");
        var body = SectionContent(header, role, line, _dogfoodSummary, settings);
        var roster = new DockPanel();
        var rosterHeader = new DockPanel();
        DockPanel.SetDock(_refresh, Dock.Right);
        rosterHeader.Children.Add(_refresh);
        rosterHeader.Children.Add(SectionContent("房间在线角色", _membersStatus));
        roster.Children.Add(rosterHeader);
        DockPanel.SetDock(rosterHeader, Dock.Top);
        _serviceStatus.FontSize = 12;
        DockPanel.SetDock(_serviceStatus, Dock.Top);
        roster.Children.Add(_serviceStatus);
        roster.Children.Add(new ScrollViewer
        {
            Content = _roomCards, Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        var room = new Grid();
        room.RowDefinitions.Add(new() { Height = GridLength.Auto });
        room.RowDefinitions.Add(new());
        var summary = new ScrollViewer
        {
            Content = Card(body, new()), Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var rosterCard = Card(roster, new(0, 12, 0, 0));
        Grid.SetRow(rosterCard, 1);
        room.Children.Add(summary);
        room.Children.Add(rosterCard);
        room.SizeChanged += (_, e) =>
        {
            summary.MaxHeight = Math.Max(0, e.NewSize.Height - 180);
            actions.MaxWidth = Math.Max(120, Math.Min(370, e.NewSize.Width * .54));
        };
        return room;
    }

    private static Border CreateRoomCard(string? roomKey)
    {
        var heading = Text("", "TextPrimary");
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(4, 0, 4, 6);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        var members = new ListBox { Focusable = false, Template = RoomMembersTemplate };
        members.SetResourceReference(StyleProperty, "GlassListBox");
        KeyboardNavigation.SetTabNavigation(members, KeyboardNavigationMode.Once);
        var card = Card(new StackPanel { Children = { heading, members } }, new Thickness());
        card.CornerRadius = new CornerRadius(12);
        card.Tag = new RoomRoster(roomKey, heading, members);
        return card;
    }

    private sealed class RoomCardPanel : Panel
    {
        private const double PreferredCardWidth = 320;
        private const double Gap = 12;

        protected override Size MeasureOverride(Size availableSize) =>
            Layout(double.IsPositiveInfinity(availableSize.Width) ? PreferredCardWidth : availableSize.Width, arrange: false);

        protected override Size ArrangeOverride(Size finalSize)
        {
            Layout(finalSize.Width, arrange: true);
            return finalSize;
        }

        private Size Layout(double width, bool arrange)
        {
            int count = InternalChildren.Count;
            int columns = Math.Min(count, Math.Max(1, (int)((width + Gap) / (PreferredCardWidth + Gap))));
            if (columns == 0) return new Size(width, 0);

            double cardWidth = (width - Gap * (columns - 1)) / columns;
            var constraint = new Size(cardWidth, double.PositiveInfinity);
            double top = 0;
            for (int start = 0; start < count; start += columns)
            {
                int end = Math.Min(start + columns, count);
                double rowHeight = 0;
                for (int index = start; index < end; index++)
                {
                    var card = InternalChildren[index];
                    if (!arrange) card.Measure(constraint);
                    rowHeight = Math.Max(rowHeight, card.DesiredSize.Height);
                }
                if (arrange)
                    for (int index = start; index < end; index++)
                        InternalChildren[index].Arrange(new Rect((index - start) * (cardWidth + Gap), top, cardWidth, rowHeight));
                top += rowHeight + Gap;
            }
            return new Size(width, top - Gap);
        }
    }

    private static Border Card(FrameworkElement child, Thickness margin)
    {
        var card = new Border { Child = child, Margin = margin, Padding = new Thickness(14) };
        card.SetResourceReference(StyleProperty, "DesktopCard");
        return card;
    }

    private static TextBlock Text(string value, string brush)
    {
        var block = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    private void LoadSessions()
    {
        var previous = _sessionTabs.SelectedItem as SessionTab;
        var accounts = CoopRideLaunch.LocalAccounts();
        var tabs = accounts.Select(account => new SessionTab(account.UserName, account.Id)).ToArray();
        _sessionTabs.ItemsSource = tabs;
        _sessionTabs.SelectedItem = tabs.FirstOrDefault(tab => tab == previous) ?? tabs.FirstOrDefault();
    }

    private void SelectSession(string accountId)
    {
        if (_sessionTabs.ItemsSource is IEnumerable<SessionTab> tabs && tabs.FirstOrDefault(tab => tab.AccountId == accountId) is { } tab)
            _sessionTabs.SelectedItem = tab;
    }

    private void SwitchSession()
    {
        if (_editing != null) FinishEdit();
        _status.Text = "";
        LoadAccounts(SelectedAccountId);
        LoadMine(resetRoster: _loadedOrigin != CoopPresenceAccess.Origin);
        UpdatePotSection();
        if (ViewingLog) RefreshEvents();
    }

    private CoopWaitRoomSeat[] RolesForSession()
    {
        if (_sessionTabs.SelectedItem is not SessionTab tab || _getAccess() is not CoopPresenceAccess access) return [];
        return access.ConfiguredSeats()
            .Where(seat => access.ReadRoleSettings(seat.Selection)?.LocalAccountId == tab.AccountId).ToArray();
    }

    private void RenderRoleHeader()
    {
        var access = _getAccess() as CoopPresenceAccess;
        var selected = _bindingChoice.SelectedItem as CoopWaitRoomSeat;
        bool editingAvailable = !_changingBinding && !_roomRefreshing && _roleEditor.IsEnabled;
        _bindingChoice.Visibility = BindingConflict ? Visibility.Visible : Visibility.Collapsed;
        _bindingChoice.IsEnabled = editingAvailable;
        AutomationProperties.SetName(_bindingChoice, "选择要保留绑定的角色");
        _bindingHint.Visibility = BindingConflict ? Visibility.Visible : Visibility.Collapsed;
        _bindingHint.Text = "选择要保留的角色。其他角色将解除与本会话的绑定，原有截图和历史会保留。在线角色需先下线。";
        _roleSummary.Text = BindingConflict ? "同一会话有多个旧绑定" :
            BoundRole is { } bound && access?.ReadRoleSettings(bound.Selection) is { } saved
                ? $"{saved.Name} · {(saved.Main ? "大号" : "小号")}" : "未绑定角色";
        _roleSummary.ToolTip = BoundRole?.Label;
        _keepBinding.Visibility = BindingConflict ? Visibility.Visible : Visibility.Collapsed;
        _keepBinding.IsEnabled = editingAvailable && selected != null;
        bool canOffline = BindingConflict && selected != null && access?.IsRoleOffline(selected.Selection) == false;
        _offlineBindingChoice.Visibility = canOffline ? Visibility.Visible : Visibility.Collapsed;
        _offlineBindingChoice.IsEnabled = editingAvailable && canOffline;
        _edit.Visibility = !_showPots && (CanAddRole || BoundRole != null) ? Visibility.Visible : Visibility.Collapsed;
        _edit.IsEnabled = editingAvailable;
        _edit.Content = CanAddRole ? "添加角色" : "编辑角色";
        AutomationProperties.SetName(_edit, CanAddRole ? "添加会话角色" : "编辑角色设置");
        _roleEditor.Visibility = _editing.HasValue || CanAddRole ? Visibility.Visible : Visibility.Collapsed;
        if (_sections.SelectedIndex == RolesPage)
            RenderRoleDetails(access, BoundRole ?? (BindingConflict ? selected : null));
    }

    private void RenderRoleDetails(CoopPresenceAccess? access, CoopWaitRoomSeat? seat)
    {
        bool show = !_editing.HasValue && !CanAddRole;
        _roleDetails.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        string details;
        if (seat != null && access?.ReadRoleSettings(seat.Selection) is { } saved)
        {
            string session = (_sessionTabs.SelectedItem as SessionTab)?.Label ?? "未选择";
            details = $"昵称　{saved.Name}\n游戏 UID　{saved.Uid}\n角色类型　{(saved.Main ? "大号" : "小号")}\n" +
                $"本机会话　{session}";
            bool light = _launchSettings.IndependentGuest(saved.LocalAccountId);
            if (saved.Main)
                details += $"\n联机发车配置组　{Group(saved.GroupName)}\n单人狗粮批发配置组　{Group(saved.SoloGroupName)}";
            var alternate = saved.Main ? saved.StandbyGroupName : saved.GroupName;
            details += "\n小号占位　" + (saved.Main && string.IsNullOrEmpty(alternate) ? "不兼任小号" :
                light || alternate == CoopRideRules.IndependentGuestGroup ? "轻量执行器" : "BGI · " + Group(alternate));
        }
        else
            details = BindingConflict ? "请在上方选择角色，查看已保存的配置。" :
                "当前没有可查看的会话角色。";

        if (_roleDetails.Text != details) _roleDetails.Text = details;

        static string Group(string name) => string.IsNullOrWhiteSpace(name) ? "未配置" : name;
    }

    private void OfflineBindingChoice()
    {
        if (!BindingConflict || _bindingChoice.SelectedItem is not CoopWaitRoomSeat seat || !_sessionRoles.Contains(seat)) return;
        Run(false, target: seat.Selection);
    }

    private void KeepSessionRole()
    {
        if (IsBusy || _activity is not { } activity || _getAccess() is not CoopPresenceAccess access || !BindingConflict ||
            SelectedAccountId is not { } accountId || _bindingChoice.SelectedItem is not CoopWaitRoomSeat seat || !_sessionRoles.Contains(seat)) return;
        if (!ThemedMessage.Confirm(Window.GetWindow(this), "确认会话角色", $"保留「{seat.Label}」作为此会话的角色？其他角色将解除与本会话的绑定，截图和历史会保留。") ||
            IsBusy || _activity != activity || SelectedAccountId != accountId || _getAccess() != access ||
            !ReferenceEquals(_bindingChoice.SelectedItem, seat)) return;
        _pending = KeepSessionRoleAsync(access, seat, accountId, activity.Token);
    }

    private async Task KeepSessionRoleAsync(CoopPresenceAccess access, CoopWaitRoomSeat seat, string accountId, CancellationToken ct)
    {
        _changingBinding = true;
        _sessionTabs.IsEnabled = false;
        RenderRoleHeader();
        try
        {
            await access.KeepSessionRoleAsync(seat.Selection, accountId, ct);
            if (ct.IsCancellationRequested) return;
            LoadSessions();
            SelectSession(accountId);
            LoadMine();
            _status.Text = $"已保留「{seat.Label}」与本会话的绑定。";
            CoopModuleActivity.Write(accountId, seat.Selection.Seat, "确认角色绑定", "会话角色已保存");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (!ct.IsCancellationRequested)
                _status.Text = error is IOException or UnauthorizedAccessException ? "暂时无法保存角色绑定。" : error.Message;
        }
        finally
        {
            _changingBinding = false;
            _sessionTabs.IsEnabled = true;
            if (!ct.IsCancellationRequested)
            {
                Render();
                if (BoundRole != null) _edit.Focus();
            }
        }
    }

    private void OpenSection()
    {
        if (_showPots) return;
        int page = _sections.SelectedIndex;
        if (page < 0 || page >= _workspaces.Length) return;
        ShowWorkspace(_workspaces[page]);
        UpdatePotSection();
        UpdateScheduleSubscription();
        UpdateRideHistorySubscription();
        if (page == LogPage) RefreshEvents();
        if (page == RoomSettingsPage) _roomSettings.Refresh(force: true);
        Render();
        if (page == SchedulePage) _schedule.RefreshActions();
    }

    private void UpdateScheduleSubscription()
    {
        bool track = _activity != null && !_showPots && _sections.SelectedIndex == SchedulePage;
        if (track == _trackingSchedule) return;
        _trackingSchedule = track;
        if (track) ConfigStore.ConfigurationChanged += ScheduleConfigChanged;
        else ConfigStore.ConfigurationChanged -= ScheduleConfigChanged;
    }

    private void ScheduleConfigChanged(AppConfig config)
    {
        if (!ReferenceEquals(config, App.Config) || Dispatcher.HasShutdownStarted ||
            Interlocked.Exchange(ref _scheduleRefreshPosted, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _scheduleRefreshPosted, 0);
            if (!_trackingSchedule) return;
            _schedule.RefreshStatus();
            _alternateSchedule.UpdateButtons();
        }, DispatcherPriority.DataBind);
    }

    private void RenderService()
    {
        string connection = _loadedOrigin.Length == 0 ? "未配置联机服务器，请到网络设置填写地址。" : _roomFailure is { } failure
            ? "房间列表刷新未成功，将自动重试 · " + failure : _rosterKnown ? "联机后台已连接"
            : _roomRefreshing ? "正在连接联机后台…" : "联机后台等待刷新";
        if (_lastRoomSuccess is { } observed) connection += " · 最近成功刷新 " + Local(observed);
        _serviceStatus.Text = connection;
        _serviceStatus.SetResourceReference(TextBlock.ForegroundProperty, _roomFailure == null ? "TextSecondary" : "RoseBrush");
    }

    private void RenderWorkspace(CoopSelection? selected)
    {
        RenderService();
        if (_showPots) return;
        switch (_sections.SelectedIndex)
        {
            case RoomPage:
                RenderRoomStatus(selected);
                RenderMemberList();
                break;
            case SchedulePage:
                RenderSchedule(selected);
                break;
            case RidesPage:
                RenderRides();
                break;
        }
    }

    private void RenderRoomStatus(CoopSelection? selected)
    {
        var role = BoundRole;
        var session = _sessionTabs.SelectedItem as SessionTab;
        var status = selected is { } choice && _getAccess() is CoopPresenceAccess access
            ? access.ReadRoleStatus(choice) : null;
        var moderation = selected is { } moderated && _getAccess() is CoopPresenceAccess currentAccess
            ? ReadHostModerationReason?.Invoke(currentAccess, moderated) : null;
        var member = role == null ? null : _latest.FirstOrDefault(item => item.Seat == role.Selection.Seat);
        string effectiveRole = member != null && status?.Settings.Main == true
            ? member.Role == "alternate" ? " · 占位号" : " · 房主" : "";
        string online = BindingConflict ? "请先确认本会话的角色绑定。" : role == null ? "当前会话未绑定角色。" : !_rosterKnown ? "角色在线状态未知。"
            : member != null ? $"角色在线{effectiveRole} · {member.DisplayRoom}。" : moderation switch
            {
                "frozen" => "最近一次联机因角色或账号被冻结而中断或被拒。解冻后可重新上线。",
                _ when _roomSettings.MaintenanceActive => "角色离线。联机维护期间暂停上线。",
                "admin-offline" => "管理员已让该角色下线。可手动重新上线。",
                _ when selected is { } paused && _getAccess() is CoopPresenceAccess active &&
                    CoopRideRules.GuestPaused(active, paused) => "小号连续两车执行失败，已暂停复排。手动上线成功后恢复。",
                _ => "角色离线。"
            };
        _currentRole.Text = $"当前会话 {session?.Label ?? "未选会话"} · {_roleSummary.Text}";
        _onlineSummary.Text = status?.Online.FreshUntil is { } until ? online + " 已确认席位有效至 " + Local(until) : online;
        _stageSummary.Text = StageText(status);
        _launchSummary.Text = status is { RideIsCurrent: true, Ride: { } activeRide }
            ? _launchSettings.Progress(activeRide.LocalAccountId, activeRide.Ride) ?? LaunchText(status.LaunchState)
            : LaunchText(status?.LaunchState);
        _bgiSummary.Text = BgiText(session?.AccountId);
        var state = session?.AccountId is { } id ? AccountStateCenter.Get(id) : null;
        var today = DogfoodRecordReader.CurrentBusinessDay();
        var route = AccountOverviewData.ReadDogfood(state, today).Route;
        var totals = state?.BusinessDogfoodByMode;
        string dayStatus = state == null || !AccountStateCenter.IsSnapshotCurrent ? "等待数据中心" :
            route is "A" or "B" ? $"今日 {route} 线" :
            totals?.Day == today && (totals.SoloExp > 0 || totals.SoloMora > 0) ? "今日已跑 · 线路待确认" :
            "今日还没跑狗粮";
        _dogfoodSummary.Text = totals?.Day == today
            ? $"{dayStatus}\n单机收益　狗粮经验 {totals.SoloExp:N0}　摩拉 {totals.SoloMora:N0}\n联机收益　狗粮经验 {totals.CoopExp:N0}　摩拉 {totals.CoopMora:N0}"
            : $"{dayStatus}\n单机收益　待统计\n联机收益　待统计";
    }

    private void RenderSchedule(CoopSelection? selection)
    {
        CoopMainOnlineKey? key = null;
        Account? account = null;
        string? soloGroup = null;
        string? standbyGroup = null;
        CoopPresenceAccess? alternateAccess = null;
        CoopSelection? alternate = null;
        if (selection is { } selected && _getAccess() is CoopPresenceAccess access && access.ReadRoleSettings(selected) is { } role &&
            SelectedAccountId == role.LocalAccountId)
        {
            account = CoopRideLaunch.LocalAccounts().SingleOrDefault(candidate => candidate.Id == role.LocalAccountId);
            if (CoopMainOnlineRuntime.Available && CoopMainOnlineKey.TryFrom(access.ConfiguredRole(selected), out var main))
            {
                key = main;
                soloGroup = role.SoloGroupName;
                standbyGroup = role.StandbyGroupName;
            }
            else if (account != null && !role.Main)
            {
                alternateAccess = access;
                alternate = selected;
                standbyGroup = role.GroupName;
            }
        }

        _planHint.Text = BindingConflict ? "请先在上方确认本会话的角色绑定。"
            : account == null ? "请选择已绑定本机会话的角色。可在「角色与配置组」添加或绑定。"
            : key != null ? "可分别设置手动上线后的任务和每日排程。"
            : alternate is { } small && alternateAccess?.HasRoleImage(small) != true ? "请在「角色与配置组」补传游戏内名片截图后上线。"
            : alternate != null ? "小号按计划上线等车。停止上线时间限制新的上线和复排。"
            : "狗粮排程暂不可用。";
        _mainRoleWindow.SetSeat(key, account, standbyGroup);
        bool usesRoleWindow = key is { } mainKey && account != null && _launchSettings.RoleWindow(mainKey, account.Id) != null;
        if (usesRoleWindow && !BindingConflict && selection is { } current && _getAccess() is CoopPresenceAccess active)
        {
            try
            {
                if (active.StoppedUntilNextStart(current) is { } start)
                    _planHint.Text = $"本轮自动上线已暂停。下次 {start:HH:mm:ss} 恢复排程，手动占位也需先完成单人狗粮。";
                else if (active.RoleWindow(current) is { } window && window.RoleAt(DateTime.Now) == LocalRole.Alternate &&
                    account != null && CoopSoloPrerequisite.WaitingReason(account.Id, DateTime.Now) is { } reason)
                    _planHint.Text = reason;
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.IO.InvalidDataException)
            {
                _planHint.Text = "无法读取手动下线记录，已暂停自动上线。请检查数据目录。";
            }
        }
        _schedule.SetSeat(usesRoleWindow ? null : key, account, soloGroup);
        _manualHostTask.SetSeat(key, account);
        _alternateSchedule.SetSeat(alternateAccess, alternate);
        _alternateSchedule.SetAccount(alternate != null ? account?.Id : null);
        _departure.IsEnabled = account != null;
        RenderGuestMenu(account != null && (alternate != null || key != null && !string.IsNullOrEmpty(standbyGroup)), key != null);
        ReadDeparture(account?.Id);
        if (!Equals(_closeGameSettingStatus.Tag, account?.Id))
        {
            _closeGameSettingStatus.Tag = account?.Id;
            _closeGameSettingStatus.Text = "";
        }
    }

    private void ReadDeparture(string? id)
    {
        _readingDeparture = true;
        try
        {
            var policy = id == null ? null : _launchSettings.RecoveryFor(id);
            _departureMode.SelectedIndex = policy != null ? 1 : id != null && _launchSettings.CloseGameBeforeLaunch(id) ? 2 : 0;
            _restartMenu.IsChecked = policy?.RestartOnMenuTimeout == true;
            _retryStartup.IsChecked = policy?.RetryStartup == true;
            _restartMenu.Visibility = _retryStartup.Visibility = _engineState.Visibility =
                policy == null ? Visibility.Collapsed : Visibility.Visible;
            _engineState.Text = policy == null ? "" : SupportsCapability(LightEngine, SoulLink.CoopSeat.Job.EnsureWorld)
                ? "轻量执行器已就绪。登录、验证和未知界面不会自动操作。"
                : "请启用或更新轻量执行器。不可用时按原流程启动，不自动重试。";
        }
        finally { _readingDeparture = false; }
    }

    private void SaveDepartureGameSetting()
    {
        if (_readingDeparture || SelectedAccountId is not { } accountId || !_departure.IsEnabled || _departureMode.SelectedIndex < 0) return;
        try
        {
            _launchSettings.SaveDeparture(accountId, _departureMode.SelectedIndex == 2, _departureMode.SelectedIndex == 1
                ? new(_restartMenu.IsChecked == true, _retryStartup.IsChecked == true) : null);
            ReadDeparture(accountId);
            _closeGameSettingStatus.Text = "已保存当前会话的发车设置。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReadDeparture(accountId);
            _closeGameSettingStatus.Text = "暂时无法保存发车设置。";
        }
    }

    private static string StageText(CoopRoleStatus? status)
    {
        if (status?.Ride is not { } ride)
            return status?.Online.Online == CoopWriteOutcome.Confirmed ? "已确认上线，等待分配车次。" : "尚无已确认的排队或分配。";
        string admission = status.Entry?.AttemptId == ride.Ride ? $"游戏内已观察到 {status.Entry.Guests.Length} 名小号入场"
            : status.Release?.AttemptId == ride.Ride ? "已收到本角色入场与释放凭据" : "没有可核验的游戏内入场记录";
        string release = status.Release?.AttemptId == ride.Ride ? status.Release.Closed ? "释放流程已结束"
            : $"已确认释放，等待处理（最早 {Local(status.Release.DueAt)}）"
            : status.Entry is { Unsent.Length: > 0 } entry ? $"{entry.Unsent.Length} 项释放等待后台回执" : "暂无已确认释放";
        string phase = status.RideIsCurrent ? "已分配车次" : "上一次已记录车次";
        return $"{phase} {Local(ride.StartedAt)} · {admission} · {release}。";
    }

    private static string LaunchText(LocalExecutionState? state) => state switch
    {
        LocalExecutionState.Pending => "发车已记录，正在等待 BetterGI 启动结果。",
        LocalExecutionState.Running => "发车时已确认 BetterGI 启动。",
        LocalExecutionState.Unknown => "未能确认发车后的 BetterGI 启动。",
        _ => "暂无本模块发起的 BetterGI 启动记录。"
    };

    private static string BgiText(string? id)
    {
        if (id == null) return "未绑定本机 Windows 会话，无法读取 BetterGI 状态。";
        if (!AccountStateCenter.IsSnapshotCurrent || AccountStateCenter.Get(id) is not { } snapshot)
            return "会话状态尚未由数据中心核实。";
        if (!snapshot.HasSession) return "Windows 会话未登录，暂无法运行 BetterGI。";
        return snapshot.BgiRunning ? "数据中心已确认 BetterGI 正在运行。" : "数据中心当前未发现 BetterGI 进程。";
    }

    private StackPanel BuildLaunchSpacing()
    {
        var saved = _launchSettings.Current;
        var enabled = new CheckBox { Content = "本机发车错峰启动", IsChecked = saved.Enabled, Margin = new(0, 0, 0, 4) };
        var interval = new TextBox
        {
            Text = saved.Seconds.ToString(CultureInfo.InvariantCulture),
            Width = 56, MaxLength = 2, IsEnabled = saved.Enabled
        };
        var label = new Label { Content = "启动间隔（秒）", Target = interval, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        var save = new Button { Content = "保存", Margin = new(8, 0, 0, 0) };
        save.SetResourceReference(StyleProperty, "GhostButton");
        var feedback = Text("", "TextSecondary");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        enabled.Checked += (_, _) => interval.IsEnabled = true;
        enabled.Unchecked += (_, _) => interval.IsEnabled = false;
        save.Click += (_, _) =>
        {
            bool active = enabled.IsChecked == true;
            int seconds = _launchSettings.Current.Seconds;
            if (active && (!int.TryParse(interval.Text, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) ||
                           seconds is < 1 or > 30))
            {
                feedback.Text = "请输入 1 到 30 秒。";
                interval.Focus();
                return;
            }
            try
            {
                _launchSettings.Save(_launchSettings.Current with { Enabled = active, Seconds = seconds });
                interval.Text = seconds.ToString(CultureInfo.InvariantCulture);
                feedback.Text = active ? $"已保存，本机错峰间隔 {seconds} 秒。" : "已保存，本机错峰启动已关闭。";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                feedback.Text = "暂时无法保存本机启动间隔。";
            }
        };

        return new StackPanel
        {
            Margin = new(0, 2, 0, 4),
            Children = { enabled, new WrapPanel { Children = { label, interval, save } }, feedback }
        };
    }

    private static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private void RefreshEvents()
    {
        if (!ViewingLog || _activity is not { } life || !_readEvents.IsCompleted) return;
        _logFilter.Visibility = PotLogSelected ? Visibility.Collapsed : Visibility.Visible;
        if (SelectedAccountId is not { } account)
        {
            _activityItems.Text = "请选择已绑定的本机 Windows 会话。";
            return;
        }
        _activityItems.Text = "正在读取本会话的联机日志…";
        _readEvents = ShowEventsAsync(account, life.Token);
    }

    private async Task ShowEventsAsync(string account, CancellationToken ct)
    {
        try
        {
            var events = await Task.Run(() => CoopModuleActivity.Read(account, ct), ct);
            if (ct.IsCancellationRequested || SelectedAccountId != account || !ViewingLog) return;
            _logFilter.Visibility = PotLogSelected ? Visibility.Collapsed : Visibility.Visible;
            events = events.Where(item => CoopExecutorActivity.MatchesLog(item.Action, PotLogSelected,
                _logFilter.SelectedIndex)).ToArray();
            _activityItems.Text = events.Length == 0
                ? "本会话近七天没有符合条件的日志。"
                : string.Join("\n", events.Select(item => $"{Local(item.At)} · {item.Action} · {item.Result}" +
                    (item.Reason == null ? "" : " · " + item.Reason)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            if (!ct.IsCancellationRequested && SelectedAccountId == account) _activityItems.Text = "暂无法读取本会话的联机日志。";
        }
        finally
        {
            if (!ct.IsCancellationRequested && SelectedAccountId != account && ViewingLog)
                _ = Dispatcher.InvokeAsync(RefreshEvents, System.Windows.Threading.DispatcherPriority.Background);
        }
    }
}
