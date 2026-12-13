using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed record PotParticipant(string Uid, string Avatar);
internal sealed record PotRoom(string? Id, string[]? MainUids, string[]? AltUids, string[] Routes,
    string State, int Count, int Capacity, bool NeedKazuha, bool CanClose, int ActiveTeams,
    int Round, string? Host, Dictionary<string,string>? Invites, PotParticipant[]? Participants)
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
    internal PotRoom? SelectedRoom => rooms.SelectedItem is PotRoom { Id: not null } room ? room : null;
    private readonly StackPanel roomPanel = new(), details = new(), members = new(), roomActions = new();
    private Action? refreshRooms;
    private bool requestedRooms;
    private readonly Button hall = ButtonFor("返回公共厅");
    private readonly TextBox invite = Field("", "本 UID 专属房号", 310),
        mains = Field("", "大号 UID", 320), alts = Field("", "小号 UID", 320);
    private bool lockedPlan;
    private readonly ComboBox rooms = new() { MinWidth = 196, Margin = new(0,4,12,4) };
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
        requestedRooms = false;
        wantedRoom = role?.Room ?? "";
        publicPlan = role?.Routes is { } plan && PotRoutes.Valid(plan) ? plan : PotRoutes.Hashes.Keys.ToArray();
        teamPlan = publicPlan;
        lockedPlan = false;
        if (!Single) SelectRoutes(teamPlan);
        changingRooms = true;
        rooms.ItemsSource = new[] { "公共厅" };
        rooms.SelectedIndex = wantedRoom.Length == 0 ? 0 : -1;
        changingRooms = false;
        details.Children.Clear();
        members.Children.Clear();
        roomActions.Children.Clear();
        invite.Clear();
        mains.Clear();
        alts.Clear();
        hall.Visibility = wantedRoom.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        details.Children.Add(Label(wantedRoom.Length > 0 ? "请刷新房间，核对已保存的私人房或固定车队。" : "4 人满员自动发车，每人轮流当一次房主。"));
    }

    internal void LoadRoomsOnce()
    {
        if (requestedRooms || Busy || role == null || Rooms == null || page is not (Page.Match or Page.Rooms)) return;
        requestedRooms = true;
        refreshRooms?.Invoke();
    }


    private Dictionary<string, Job> Jobs(RouteRole selected, string[] plan, bool single, bool exitOnly) =>
        new() { [selected.Id] = new Job("", 0, "", selected.Uid, "", [],
            guest ? "" : PotRoutes.AvatarKey(avatar.Text), plan, null, single, TestGuest: guest,
            ExitOnly: exitOnly, TeamName: guest ? "" : team.Text.Trim(), Rotation: !single) };

    private bool CheckPlan(Dictionary<string, Job> jobs)
    {
        if (jobs.Values.Any(j => !PotRoutes.ValidName(j.TeamName) || !PotRoutes.ValidName(j.Avatar)))
            status.Text = "请在「角色配置」填写队伍名和出战角色名。";
        else if (!PotRoutes.ValidQueue(jobs))
            status.Text = "请在「角色配置」核对 UID 并选择至少一条 07 至 10 路线。";
        else if (!string.IsNullOrEmpty(wantedRoom) && SelectedRoom == null)
            status.Text = "上次的房间尚未载入，请在「房间与匹配」刷新或选择公共厅。";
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

    private void BuildRooms()
    {
        form.Children.Add(roomPanel);
        AutomationProperties.SetName(rooms, "盗罐房间");
        var refresh = ButtonFor("刷新房间");
        roomPanel.Children.Add(new WrapPanel { Children = { rooms, refresh, hall } });
        roomPanel.Children.Add(details);
        roomPanel.Children.Add(members);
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
        refreshRooms = () => Query("rooms");
        refresh.Click += (_, _) => refreshRooms();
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
                    var list = await Rooms(new { version, op = "rooms", uid, invite = ticket, bind = ticket != null, routes = plan }, source.Token);
                    if (list.Length == 0 || list[0].Id != null || list.Skip(1).Any(r =>
                        !Guid.TryParseExact(r.Id, "N", out _) || r.Roster.Length != r.Capacity || !PotRoutes.Valid(r.Routes)))
                        throw new InvalidOperationException();
                    if (ticket != null)
                    {
                        var found = list.Last();
                        if (found.Id == null || !found.Roster.Contains(uid)) throw new InvalidOperationException();
                        wantedRoom = found.Id;
                        invite.Clear();
                    }
                    changingRooms = true;
                    rooms.ItemsSource = list;
                    rooms.SelectedIndex = string.IsNullOrEmpty(wantedRoom) ? 0 : Array.FindIndex(list, r => r.Id == wantedRoom);
                    changingRooms = false;
                    ShowRoom();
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
                    form.IsEnabled = true;
                    cancellation = null;
                    stop.IsEnabled = false;
                    Render();
                    Finished?.Invoke();
                }
            }
        }
        void ShowRoom()
        {
            status.Text = "";
            details.Children.Clear();
            var room = rooms.SelectedItem as PotRoom;
            members.Children.Clear();
            roomActions.Children.Clear();
            hall.Visibility = string.IsNullOrEmpty(wantedRoom) ? Visibility.Collapsed : Visibility.Visible;
            if (!lockedPlan) publicPlan = Single ? teamPlan : Plan();
            lockedPlan = SelectedRoom != null;
            teamPlan = SelectedRoom?.Routes ?? publicPlan ?? teamPlan;
            if (!Single) SelectRoutes(teamPlan);
            Render();
            if (room == null)
            {
                if (string.IsNullOrEmpty(wantedRoom)) details.Children.Add(Label("4 人满员自动发车，每人轮流当一次房主。"));
                return;
            }
            details.Children.Add(Label($"{room.Count}/{room.Capacity} 人" + (room.NeedKazuha ? " · 缺万叶" : "") +
                (room.Id == null ? $" · 进行中 {room.ActiveTeams} 队" : "") +
                (room.Round > 0 ? $" · 第 {room.Round} 轮 · 房主 {room.Host}" : "") +
                " · 路线 " + string.Join("、", room.Routes)));
            if (room.Id == null)
            {
                details.Children.Add(Label("4 人满员自动发车，每人轮流当一次房主。"));
                foreach (var participant in room.Participants ?? [])
                    members.Children.Add(Label($"{participant.Uid} · {participant.Avatar}"));
                return;
            }
            foreach (var uid in room.Roster)
            {
                var avatar = room.Participants?.FirstOrDefault(p => p.Uid == uid)?.Avatar ?? "未上线";
                var row = new WrapPanel { Children = { Label($"{(room.Hosts.Contains(uid) ? "轮值" : "随队")} · {uid} · {avatar}") } };
                if (room.Invites?.GetValueOrDefault(uid) is { } number)
                {
                    var copy = ButtonFor("复制专属房号");
                    AutomationProperties.SetName(copy, uid + " 复制专属房号");
                    copy.Click += (_, _) =>
                    {
                        try { Clipboard.SetText(number); status.Text = $"已复制 {uid} 的专属房号。"; }
                        catch { status.Text = "剪贴板忙，请稍后再试。"; }
                    };
                    copy.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = management });
                    row.Children.Add(copy);
                }
                members.Children.Add(row);
            }
            if (room.CanClose)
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
