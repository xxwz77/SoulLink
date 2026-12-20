using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed record PotParticipant(string Uid, string? Avatar, bool Self = false)
{
    internal string DisplayAvatar => string.IsNullOrWhiteSpace(Avatar) ? "未知角色" : Avatar;
}
internal sealed record PotRoom(string? Id, string[]? MainUids, string[]? AltUids, string[] Routes,
    string State, int Count, int Capacity, bool NeedKazuha, bool CanClose, int ActiveTeams,
    int Round, string? Host, Dictionary<string,string>? Invites, PotParticipant[]? Participants, int? WaitingCount = null)
{
    internal string[] Roster => [.. MainUids ?? [], .. AltUids ?? []];
    internal string[] Hosts => AltUids is { Length: > 0 } ? AltUids : MainUids ?? [];
    public override string ToString() => Id == null ? "公共厅" :
        (AltUids is [] ? "固定车队" : "大小号私人房") + " · " + Id[..6];
}

internal sealed partial class RoutePanel
{
    internal Func<object, CancellationToken, Task<PotRoom[]>>? Rooms { get; set; }
    internal Action<Dictionary<string, Job>, string>? SavePlan { get; set; }
    private PotRoom? CurrentRoom => rooms.SelectedIndex >= 0 && rooms.SelectedIndex < roomSnapshots.Length
        ? roomSnapshots[rooms.SelectedIndex] : null;
    internal PotRoom? SelectedRoom => CurrentRoom is { Id: not null } room ? room : null;
    private readonly StackPanel roomPanel = new(), details = new(), members = new(), roomActions = new();
    private readonly TextBlock roomFeedback = Label(""), roleSummary = Label(""), planSummary = Label("");
    private readonly Button[] roomKinds = [ButtonFor("公共厅"), ButtonFor("大小号私人房"), ButtonFor("固定车队")];
    private readonly Button configureRole = ButtonFor("角色配置");
    internal Action? OpenConfiguration { get; set; }
    private readonly UniformGrid slots = new() { Columns = 2, Margin = new(-5, 6, -5, 0) };
    private Func<CancellationToken, Task>? readRooms;
    private CancellationTokenSource? roomReadCancellation;
    internal Task RoomRead { get; private set; } = Task.CompletedTask;
    private PotRoom[] roomSnapshots = [];
    private int roomRevision;
    private bool roomCommand;
    private readonly Button hall = ButtonFor("返回公共厅");
    private readonly TextBox invite = Field("", "本 UID 专属房号", 310),
        mains = Field("", "大号 UID", 320), alts = Field("", "小号 UID", 320);
    private bool lockedPlan;
    private readonly ListBox rooms = new() { IsTabStop = true, MaxHeight = 140, Margin = new(0,4,0,6) };
    private readonly Button save = ButtonFor("保存角色配置");
    private WrapPanel routeChoices = null!;
    private string? wantedRoom;
    private string[]? publicPlan;
    private bool changingRooms;
    private static TextBox Field(string value, string name, int width)
    {
        var box = new TextBox { Text = value, Width = width, MaxLength = 32, Margin = new(0,4,10,4) };
        AutomationProperties.SetName(box, name);
        return box;
    }

    private void ResetRooms(RouteRole? role)
    {
        roomRevision++;
        roomSnapshots = [];
        wantedRoom = role?.Room ?? "";
        publicPlan = role?.Routes ?? PotRoutes.Hashes.Keys.ToArray();
        teamPlan = publicPlan;
        lockedPlan = false;
        if (!Single) SelectRoutes(teamPlan);
        changingRooms = true;
        rooms.ItemsSource = new[] { "公共厅" };
        rooms.SelectedIndex = wantedRoom.Length == 0 ? 0 : -1;
        changingRooms = false;
        UpdateRoomKinds();
        details.Children.Clear();
        slots.Children.Clear();
        members.Children.Clear();
        roomActions.Children.Clear();
        roomFeedback.Text = "";
        invite.Clear();
        mains.Clear();
        alts.Clear();
        hall.Visibility = wantedRoom.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        details.Children.Add(Label("等待刷新房间信息。"));
    }

    internal void RefreshVisibleRooms(CancellationToken ct)
    {
        if (!RoomRead.IsCompleted || roomCommand || role == null || readRooms == null ||
            page is not (Page.Match or Page.Rooms) || ct.IsCancellationRequested) return;
        RoomRead = ReadAsync(readRooms);
        async Task ReadAsync(Func<CancellationToken, Task> read)
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
            roomReadCancellation = source;
            try { await read(source.Token); }
            finally { roomReadCancellation = null; }
        }
    }

    internal void CancelRoomRead() => roomReadCancellation?.Cancel();

    private Dictionary<string, Job> Jobs(RouteRole selected, string[] plan, bool single, bool exitOnly) =>
        new() { [selected.Id] = new Job("", 0, "", selected.Uid, "", [],
            guest ? "" : PotRoutes.AvatarKey(avatar.Text), plan, null, single, TestGuest: guest,
            ExitOnly: exitOnly, TeamName: guest ? "" : team.Text.Trim(), Rotation: !single,
            SaveScreenshots: single && saveScreenshots.IsChecked == true) };

    private bool CheckPlan(Dictionary<string, Job> jobs)
    {
        if (jobs.Values.Any(j => j.TeamName.Length != 0 && !PotRoutes.ValidName(j.TeamName) ||
                                 j.Avatar.Length != 0 && !PotRoutes.ValidName(j.Avatar)))
            status.Text = "请核对「角色配置」中的队伍名和出战角色名，均可留空。";
        else if (!PotRoutes.ValidQueue(jobs))
            status.Text = "请在「角色配置」核对 UID 并选择至少一条 07 至 10 路线。";
        else if (!string.IsNullOrEmpty(wantedRoom) && SelectedRoom == null)
            status.Text = "上次的房间尚未载入，请在「房间与匹配」刷新或选择公共厅。";
        else if (SelectedRoom?.Routes.Contains("99") == true)
            status.Text = "房间包含已移除的 99 路线，请房主重建房间。";
        else if (SelectedRoom is { } room && (!room.Routes.SequenceEqual(Plan()) ||
                 jobs.Values.Any(j => !room.Roster.Contains(j.Self))))
            status.Text = "当前 UID 或路线不在所选房间，请核对名单。";
        else return true;
        return false;
    }

    internal Task<(bool, string)> ScheduleAsync(string id, Func<Action<string>, CancellationToken, Task> run, CancellationToken ct)
    {
        var task = Start();
        Pending = task;
        return task;
        async Task<(bool, string)> Start()
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cancellation = source;
            ActiveAccounts = [id];
            form.IsEnabled = start.IsEnabled = false;
            stop.IsEnabled = true;
            stop.Content = "手动下线";
            Render();
            status.Text = "自动化正在上线匹配。";
            try
            {
                await run(message => Dispatcher.InvokeAsync(() =>
                {
                    if (cancellation == source) status.Text = message;
                }), source.Token);
                return (true, status.Text = "联机盗罐已完成全部轮次。");
            }
            catch (Exception error)
            {
                ApplicationLog.Write("app", $"feature=coop_dogfood task=pots_online account={id} result={error.GetType().Name}");
                return (false, status.Text = source.IsCancellationRequested ? "已停止联机盗罐。" :
                    UserMessage(error) ?? "联机盗罐未完成，请核对房间、队伍、角色和执行器。");
            }
            finally
            {
                cancellation = null;
                ActiveAccounts = [];
                form.IsEnabled = true;
                stop.IsEnabled = false;
                Render();
                Finished?.Invoke();
            }
        }
    }

    private static int RoomKind(PotRoom room) => room.Id == null ? 0 : room.AltUids is [] ? 2 : 1;

    private void UpdateRoomKinds()
    {
        int selected = CurrentRoom is { } room ? RoomKind(room) : -1;
        for (int i = 0; i < roomKinds.Length; i++)
        {
            var tab = roomKinds[i];
            tab.IsEnabled = roomSnapshots.Any(r => RoomKind(r) == i);
            tab.ToolTip = tab.IsEnabled ? null : i == 0 ? "等待读取公共厅。" : "暂无此类房间，请在房间管理中绑定或创建。";
            tab.SetResourceReference(Control.ForegroundProperty, i == selected ? "DesktopAccent" : "TextSecondary");
            tab.SetResourceReference(Control.BackgroundProperty, i == selected ? "DesktopPanel" : "DesktopRow");
            tab.FontWeight = i == selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
        // Keep the authoritative list and its indices intact, including a missing saved room.
        for (int i = 0; i < roomSnapshots.Length; i++)
        {
            if (rooms.Items[i] is not ListBoxItem item) continue;
            var snapshot = roomSnapshots[i];
            item.Visibility = selected < 0 || selected == RoomKind(snapshot) ? Visibility.Visible : Visibility.Collapsed;
            string label = $"{snapshot}　{snapshot.Count}/{snapshot.Capacity}";
            if (AutomationProperties.GetName(item) == label) continue;
            AutomationProperties.SetName(item, label);
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var line = new DockPanel { MinHeight = 50, Margin = new(6, 0, 6, 0) };
            var count = Label($"{snapshot.Count}/{snapshot.Capacity}");
            count.Margin = new(8, 0, 0, 0);
            count.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(count, Dock.Right);
            line.Children.Add(count);
            var icon = new System.Windows.Shapes.Path
            {
                Width = 17, Height = 17, StrokeThickness = 1.4, Stretch = System.Windows.Media.Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, "PotGlyph");
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "DesktopAccent");
            line.Children.Add(RoomSymbol(icon));
            var title = Heading(snapshot.ToString());
            title.Margin = new();
            title.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(title);
            item.Content = line;
        }
    }

    private void UpdateRoomRole()
    {
        if (guest || role == null)
        {
            roleSummary.Text = planSummary.Text = "";
            return;
        }
        roleSummary.Text = $"{role.Session} · {role.Name}　UID {role.Uid}";
        planSummary.Text = string.Join(" · ", new[] { team.Text.Trim(), avatar.Text.Trim(),
            string.Join("、", teamPlan) }.Where(value => value.Length > 0));
        configureRole.Visibility = page == Page.Match && OpenConfiguration != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Grid Surface(Panel body, string brush, Thickness padding)
    {
        var card = new Grid();
        var background = new Border { IsHitTestVisible = false, BorderThickness = new(1) };
        background.SetResourceReference(Border.BackgroundProperty, brush);
        background.SetResourceReference(Border.BorderBrushProperty, "DesktopGlassEdge");
        background.SetResourceReference(Border.CornerRadiusProperty, "DesktopCardRadius");
        card.Children.Add(background);
        body.Margin = padding;
        card.Children.Add(body);
        if (brush == "DesktopPanel" && body is StackPanel)
        {
            var wave = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
            wave.SetResourceReference(StyleProperty, "LobbyWave");
            card.Children.Add(wave);
        }
        return card;
    }

    private static Border RoomHeading(string text, Button action, double inset)
    {
        var head = new DockPanel { MinHeight = 46, Margin = new(16, 0, 16, 0) };
        action.Margin = new(6, 0, 0, 0);
        action.VerticalAlignment = VerticalAlignment.Center;
        action.SetResourceReference(StyleProperty, "DesktopLink");
        DockPanel.SetDock(action, Dock.Right);
        head.Children.Add(action);
        var badge = new Image();
        badge.SetResourceReference(StyleProperty, "ThemeBadgeImage");
        head.Children.Add(badge);
        var title = Heading(text);
        title.Margin = new();
        title.FontSize = 15;
        title.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(title);
        var band = new Border
        {
            Margin = new(-inset + 1, -2, -inset + 1, 12), Child = head,
            CornerRadius = new(18, 18, 0, 0), BorderThickness = new(0, 0, 0, 1)
        };
        band.SetResourceReference(Border.BackgroundProperty, "V8HeaderBrush");
        band.SetResourceReference(Border.BorderBrushProperty, "DesktopGlassEdge");
        return band;
    }

    private void BuildRoomLayout(Button refresh)
    {
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new() { Width = new(.86, GridUnitType.Star), MinWidth = 305 });
        layout.ColumnDefinitions.Add(new() { Width = new(16) });
        layout.ColumnDefinitions.Add(new() { Width = new(1.5, GridUnitType.Star) });
        var list = new StackPanel();
        list.Children.Add(RoomHeading("联机盗罐", refresh, 14));
        var modes = new UniformGrid { Columns = 3 };
        AutomationProperties.SetName(modes, "盗罐组队方式");
        for (int i = 0; i < roomKinds.Length; i++)
        {
            int kind = i;
            var button = roomKinds[i];
            button.Margin = new(1);
            button.Padding = new(1, 7, 1, 7);
            button.FontSize = 12;
            button.BorderThickness = new(0);
            button.SetResourceReference(StyleProperty, "DesktopButton");
            ToolTipService.SetShowOnDisabled(button, true);
            button.Click += (_, _) =>
            {
                if (CurrentRoom is { } current && RoomKind(current) == kind) return;
                int index = Array.FindIndex(roomSnapshots, candidate => RoomKind(candidate) == kind);
                if (index >= 0) rooms.SelectedIndex = index;
            };
            modes.Children.Add(button);
        }
        list.Children.Add(Surface(modes, "DesktopRow", new(3)));
        list.Children.Add(rooms);
        list.Children.Add(hall);
        list.Children.Add(roomFeedback);
        roleSummary.FontWeight = FontWeights.SemiBold;
        roleSummary.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        list.Children.Add(roleSummary);
        list.Children.Add(planSummary);
        var left = Surface(list, "DesktopPanel", new(14, 3, 14, 14));
        layout.Children.Add(left);

        var detail = new StackPanel();
        configureRole.Click += (_, _) => OpenConfiguration?.Invoke();
        detail.Children.Add(RoomHeading("房间详情", configureRole, 18));
        var summary = new DockPanel();
        var art = new Image { Height = 80, MaxWidth = 153 };
        art.SetResourceReference(StyleProperty, "ThemeCornerImage");
        art.SetResourceReference(Image.SourceProperty, "V8Corner");
        DockPanel.SetDock(art, Dock.Right);
        summary.Children.Add(art);
        summary.Children.Add(details);
        details.VerticalAlignment = VerticalAlignment.Center;
        detail.Children.Add(Surface(summary, "V8HeaderBrush", new(18, 4, 12, 4)));
        detail.Children.Add(members);
        detail.Children.Add(slots);
        var right = Surface(detail, "DesktopPanel", new(18, 3, 18, 14));
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            bool stacked = e.NewSize.Width < 710;
            layout.ColumnDefinitions[1].Width = new GridLength(stacked ? 0 : 16);
            layout.ColumnDefinitions[2].Width = stacked ? new GridLength(0) : new(1.5, GridUnitType.Star);
            Grid.SetColumn(right, stacked ? 0 : 2);
            Grid.SetRow(right, stacked ? 1 : 0);
            right.Margin = stacked ? new Thickness(0, 12, 0, 0) : new();
        };
        Grid.SetColumn(right, 2);
        layout.Children.Add(right);
        roomPanel.Children.Add(layout);
    }

    private static Border RoomSymbol(UIElement symbol)
    {
        var tile = new Border
        {
            Child = symbol, Width = 35, Height = 35, CornerRadius = new(16),
            BorderThickness = new(1), Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center
        };
        tile.SetResourceReference(Border.BackgroundProperty, "DesktopPanel");
        tile.SetResourceReference(Border.BorderBrushProperty, "DesktopGlassEdge");
        return tile;
    }

    private void AddSlot(string title, string caption, Button? copy = null, bool vacant = false)
    {
        var row = new DockPanel { MinHeight = 42 };
        var symbol = Label(vacant ? "\uE8FA" : "\uE77B");
        symbol.SetResourceReference(TextBlock.ForegroundProperty, "DesktopAccent");
        symbol.FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets");
        symbol.VerticalAlignment = VerticalAlignment.Center;
        symbol.FontSize = 16;
        symbol.HorizontalAlignment = HorizontalAlignment.Center;
        symbol.Margin = new();
        row.Children.Add(RoomSymbol(symbol));
        var name = Heading(title);
        name.Margin = new(0, 0, 0, 3);
        var info = Label(caption);
        info.Margin = new();
        info.FontSize = 12;
        var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, info } };
        if (copy != null) content.Children.Add(copy);
        row.Children.Add(content);
        var seat = Surface(row, vacant ? "DesktopPanel" : "DesktopRow", new(12, 9, 12, 9));
        seat.MinHeight = 64;
        if (vacant)
        {
            ((Border)seat.Children[0]).BorderThickness = new();
            var edge = new System.Windows.Shapes.Rectangle
            {
                RadiusX = 14, RadiusY = 14, StrokeDashArray = new System.Windows.Media.DoubleCollection { 3, 2 },
                IsHitTestVisible = false
            };
            edge.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "DesktopGlassEdge");
            seat.Children.Add(edge);
        }
        seat.Margin = new(5);
        slots.Children.Add(seat);
    }

    private void BuildRooms()
    {
        form.Children.Add(roomPanel);
        rooms.SetResourceReference(StyleProperty, "GlassListBox");
        AutomationProperties.SetName(rooms, "盗罐房间列表");
        System.Windows.Input.KeyboardNavigation.SetTabNavigation(rooms, System.Windows.Input.KeyboardNavigationMode.Once);
        var refresh = ButtonFor("刷新房间");
        BuildRoomLayout(refresh);
        var lookup = ButtonFor("绑定房号");
        mains.MaxLength = alts.MaxLength = 60;
        var create = ButtonFor("创建房间");
        management.Children.Add(roomActions);
        management.Children.Add(Heading("加入房间"));
        management.Children.Add(new WrapPanel { Children = { Label("专属房号"), invite, lookup } });
        management.Children.Add(Heading("创建房间"));
        management.Children.Add(Label("用逗号分隔 UID，名单包含自己。固定车队填 4 个大号，私人房填 2–4 人，只有小号轮流当房主。"));
        management.Children.Add(new WrapPanel { Children = { Label("大号 UID"), mains } });
        management.Children.Add(new WrapPanel { Children = { Label("小号 UID"), alts, create } });
        roomPanel.Children.Add(management);
        rooms.SelectionChanged += (_, _) =>
        {
            if (changingRooms) return;
            wantedRoom = SelectedRoom?.Id ?? "";
            ShowRoom();
        };
        hall.Click += (_, _) => { wantedRoom = ""; rooms.SelectedIndex = 0; ShowRoom(); };
        readRooms = ReadRoomsAsync;
        refresh.Click += (_, _) => RefreshVisibleRooms(CancellationToken.None);
        lookup.Click += (_, _) => Query("rooms", invite.Text.Trim());
        create.Click += (_, _) => Query("create");
        save.Click += (_, _) =>
        {
            if (role == null || page != Page.Configuration || Busy) return;
            var jobs = Jobs(role, Plan(), false, false);
            if (!CheckPlan(jobs)) return;
            try
            {
                SavePlan!(jobs, SelectedRoom?.Id ?? "");
                status.Text = "已保存。自动化「联机罐子上线」使用所选会话的设置。";
            }
            catch { status.Text = "无法保存，请核对登录状态与角色绑定。"; }
        };
        static string[] Uids(string text) => text.Split([',','，',' ','、','\r','\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string[] LobbyRoutes()
        {
            var plan = SelectedRoom != null ? publicPlan : Single ? teamPlan : Plan();
            return plan != null && PotRoutes.Valid(plan) ? plan : PotRoutes.Hashes.Keys.ToArray();
        }
        static void CheckRooms(PotRoom[] list)
        {
            // Keep old rooms visible so their owners can close them. Never change a
            // shared route plan locally, as that would desynchronise the party.
            static bool KnownPlan(string[] ids) => PotRoutes.Valid(ids) ||
                ids is [.., "99"] && (ids.Length == 1 || PotRoutes.Valid(ids[..^1]));
            if (list.Length == 0 || list[0].Id != null || list.Skip(1).Any(r =>
                !Guid.TryParseExact(r.Id, "N", out _) || r.Roster.Length != r.Capacity || !KnownPlan(r.Routes)))
                throw new InvalidOperationException();
        }
        void LoadRooms(PotRoom[] list, bool background)
        {
            bool changed = !roomSnapshots.Select(r => r.Id).SequenceEqual(list.Select(r => r.Id));
            var previous = CurrentRoom;
            roomSnapshots = list;
            changingRooms = true;
            if (changed) rooms.ItemsSource = list.Select(r => new ListBoxItem { Content = r.ToString() }).ToArray();
            rooms.SelectedIndex = string.IsNullOrEmpty(wantedRoom) ? 0 : Array.FindIndex(list, r => r.Id == wantedRoom);
            changingRooms = false;
            var current = CurrentRoom;
            bool roomChanged = previous?.Id != current?.Id;
            bool rosterChanged = roomChanged || previous == null || current == null ||
                !previous.Roster.SequenceEqual(current.Roster) || !previous.Hosts.SequenceEqual(current.Hosts) ||
                (previous.Participants == null) != (current.Participants == null) ||
                !(previous.Participants ?? []).SequenceEqual(current.Participants ?? []) ||
                (previous.Invites?.Count ?? 0) != (current.Invites?.Count ?? 0) ||
                previous.Invites?.Any(invite => current.Invites?.GetValueOrDefault(invite.Key) != invite.Value) == true;
            ShowRoom(background, roomChanged, rosterChanged);
        }
        async Task ReadRoomsAsync(CancellationToken ct)
        {
            if (Rooms is not { } query || role is not { } current) return;
            int revision = roomRevision;
            var plan = LobbyRoutes();
            bool Current() => !ct.IsCancellationRequested && revision == roomRevision && role?.Uid == current.Uid &&
                plan.SequenceEqual(LobbyRoutes()) && page is (Page.Match or Page.Rooms);
            if (roomSnapshots.Length == 0) roomFeedback.Text = "正在读取房间…";
            try
            {
                var list = await query(new { version = 2, op = "rooms", uid = current.Uid, routes = plan }, ct);
                if (!Current()) return;
                CheckRooms(list);
                LoadRooms(list, background: true);
                roomFeedback.Text = SelectedRoom == null && !string.IsNullOrEmpty(wantedRoom)
                    ? "未找到已保存的房间，请核对房号或返回公共厅。" : "";
            }
            catch (Exception error)
            {
                if (Current()) roomFeedback.Text = UserMessage(error) ??
                    (roomSnapshots.Length > 0 ? "房间刷新失败，暂显示上次的结果。" : "暂无法读取房间，请检查联机服务。");
            }
        }
        void Query(string op, string? ticket = null)
        {
            if (Busy || Rooms == null) return;
            if (role?.Uid is not string uid)
            { status.Text = "请先绑定当前会话的角色。"; return; }
            if (ticket != null && !Guid.TryParseExact(ticket, "N", out _))
            { status.Text = "请填写房主为此 UID 提供的专属房号。"; return; }
            var plan = Plan();
            if (!PotRoutes.Valid(plan) && op == "create") { status.Text = "请先在「角色配置」选择 07 至 10 的路线。"; return; }
            if (!PotRoutes.Valid(plan)) plan = PotRoutes.Hashes.Keys.ToArray();
            var mainUids = Uids(mains.Text);
            var altUids = Uids(alts.Text);
            var all = mainUids.Concat(altUids).ToArray();
            if (op == "create" && (mainUids.Length == 0 || all.Length is < 2 or > 4 ||
                !all.Contains(uid) || all.Distinct().Count() != all.Length || altUids.Length == 0 && all.Length != 4 ||
                all.Any(x => x.Length is not (9 or 10) || x[0] == '0' || !x.All(char.IsAsciiDigit))))
            { status.Text = "请核对 UID，创建者须在名单内，固定车队须填四个不同的大号。"; return; }
            roomRevision++;
            roomCommand = true;
            CancelRoomRead();
            Pending = LoadAsync();
            async Task LoadAsync()
            {
                using var source = new CancellationTokenSource();
                cancellation = source;
                form.IsEnabled = start.IsEnabled = false;
                stop.IsEnabled = true;
                stop.Content = "取消";
                Render();
                status.Text = "正在读取房间…";
                try
                {
                    const int version = 2;
                    if (op == "create")
                    {
                        var created = await Rooms(new { version, op, id = Guid.NewGuid().ToString("N"), uid, mainUids, altUids, routes = plan }, source.Token);
                        wantedRoom = created.Single().Id;
                    }
                    if (op == "close")
                    {
                        await Rooms(new { version, op, id = SelectedRoom!.Id }, source.Token);
                        wantedRoom = "";
                    }
                    var list = await Rooms(new { version, op = "rooms", uid, invite = ticket, bind = ticket != null, routes = LobbyRoutes() }, source.Token);
                    CheckRooms(list);
                    if (ticket != null)
                    {
                        var found = list.Last();
                        if (found.Id == null || !found.Roster.Contains(uid)) throw new InvalidOperationException();
                        wantedRoom = found.Id;
                        invite.Clear();
                    }
                    LoadRooms(list, background: false);
                    roomFeedback.Text = "";
                    status.Text = SelectedRoom == null && !string.IsNullOrEmpty(wantedRoom)
                        ? "未找到已保存的房间，请核对房号或选择返回公共厅。" : "";
                }
                catch (Exception ex)
                {
                    status.Text = source.IsCancellationRequested ? "已取消。" : ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Conflict }
                        ? "该类型的房间已存在或正在使用，请刷新房间。" : "房间操作未完成，请核对专属房号、角色和联机服务版本。";
                    if (!source.IsCancellationRequested && UserMessage(ex) is { } message) status.Text = message;
                }
                finally
                {
                    changingRooms = false;
                    roomCommand = false;
                    form.IsEnabled = true;
                    cancellation = null;
                    stop.IsEnabled = false;
                    Render();
                    Finished?.Invoke();
                }
            }
        }
        void ShowRoom(bool background = false, bool changed = true, bool rosterChanged = true)
        {
            if (!background) status.Text = "";
            details.Children.Clear();
            var room = CurrentRoom;
            UpdateRoomKinds();
            if (rosterChanged || !background || room == null)
            {
                members.Children.Clear();
                slots.Children.Clear();
            }
            if (changed || !background || room?.CanClose != true) roomActions.Children.Clear();
            hall.Visibility = string.IsNullOrEmpty(wantedRoom) ? Visibility.Collapsed : Visibility.Visible;
            if (!lockedPlan) publicPlan = Single ? teamPlan : Plan();
            lockedPlan = SelectedRoom != null;
            teamPlan = SelectedRoom?.Routes ?? publicPlan ?? teamPlan;
            if (!Single) SelectRoutes(teamPlan);
            Render();
            if (room == null)
            {
                members.Children.Add(Label("等待读取所选房间。"));
                return;
            }
            bool matched = room.State == "matched";
            string summary = matched ? $"本队已发车 · {room.Count}/{room.Capacity} 人" : $"匹配进度 {room.Count}/{room.Capacity} 人";
            if (!matched && room.NeedKazuha) summary += " · 还需万叶";
            if (room.Id == null && room.WaitingCount is { } waiting && (matched || waiting != room.Count))
                summary += $" · 公共厅候车 {waiting} 人";
            if (room.Round > 0) summary += $" · 第 {room.Round} 轮 · 房主 {room.Host}";
            var roomTitle = Heading(room.ToString());
            roomTitle.FontSize = 19;
            roomTitle.Margin = new();
            details.Children.Add(roomTitle);
            details.Children.Add(Label(summary));
            details.Children.Add(Label("路线 " + string.Join("、", room.Routes)));
            if (room.Routes.Contains("99")) details.Children.Add(Label("99 路线已移除，请房主重建房间。"));
            if (room.Id == null)
            {
                if (background && !rosterChanged) return;
                members.Children.Add(Label("4 人满员且至少一名万叶时自动发车，每人轮流当一次房主。"));
                if (room.Participants is not { } participants)
                    members.Children.Add(Label("当前服务未提供公共厅成员明细。"));
                else
                {
                    foreach (var participant in participants)
                        AddSlot(participant.Uid + (participant.Self ? "（自己）" : ""), participant.DisplayAvatar);
                    // Only display vacancies when the returned roster accounts for the reported seats.
                    if (participants.Length == room.Count && room.Capacity is > 0 and <= 4)
                        for (int i = room.Count; i < room.Capacity; i++)
                            AddSlot("空位", "等待加入", vacant: true);
                    if (slots.Children.Count == 0) members.Children.Add(Label("暂无在线角色。"));
                }
                return;
            }
            if ((!background || rosterChanged) && room.Participants == null)
                members.Children.Add(Label("当前服务未提供房间在线状态。"));
            foreach (var uid in background && !rosterChanged ? [] : room.Roster)
            {
                var participant = room.Participants?.FirstOrDefault(p => p.Uid == uid);
                var avatar = participant == null ? room.Participants == null ? "状态未知" : "未上线" : participant.DisplayAvatar;
                string self = participant?.Self == true ? "（自己）" : "";
                Button? copy = null;
                if (room.Invites?.GetValueOrDefault(uid) is { } number)
                {
                    copy = ButtonFor("复制专属房号");
                    AutomationProperties.SetName(copy, uid + " 复制专属房号");
                    copy.Click += (_, _) =>
                    {
                        try { Clipboard.SetText(number); status.Text = $"已复制 {uid} 的专属房号。"; }
                        catch { status.Text = "剪贴板忙，请稍后再试。"; }
                    };
                    copy.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = management });
                }
                AddSlot(uid + self, (room.Hosts.Contains(uid) ? "轮值" : "随队") + " · " + avatar, copy);
            }
            if (room.CanClose && (changed || !background || roomActions.Children.Count == 0))
            {
                var close = ButtonFor("解散房间");
                close.Click += (_, _) =>
                {
                    if (MessageBox.Show("解散后原房号失效，确认解散所选房间？", "联机盗罐",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes) Query("close");
                };
                roomActions.Children.Add(close);
            }
        }
    }
}
