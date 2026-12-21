using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.CoopSeat;
using SoulLink.Plugins;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl
{
    private readonly GameLocationPicker _scheduleGamePicker = new(), _potGamePicker = new();
    private readonly Dictionary<(string Account, bool Guest), RoutePanel> _routePanels = new();
    private readonly ContentControl _potContent = new() { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private RoutePanel PanelFor(string account, bool guest)
    {
        var key = (account, guest);
        if (_routePanels.TryGetValue(key, out var existing)) return existing;
        var panel = new RoutePanel(guest, System.IO.Path.Combine(AppIdentity.DataDir, "coop-debug")) { Finished = UpdatePotSection };
        panel.SetMaintenance(_roomSettings.MaintenanceActive);
        if (!guest)
        {
            panel.OpenConfiguration = () => _potSections.SelectedIndex = (int)RoutePanel.Page.Configuration;
            panel.Rooms = (payload, ct) => LightEngine != null
                ? _roomSettingsApi.RoomsAsync(payload, ct) : throw new InvalidOperationException();
            panel.SavePlan = SavePotJobs;
        }
        panel.Run = panel.Match = (jobs, progress, ct) => RunRoutesAsync(panel, jobs, progress, ct);
        _routePanels.Add(key, panel);
        return panel;
    }

    private readonly ContentControl _seatDebug = new() { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ListBox _potSections = new()
    {
        Items = { "房间与匹配", "房间管理", "角色配置", "单人调试", "日志", "发车记录" },
        SelectedIndex = 0, Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _potTitle = Text("", "TextPrimary");
    private FrameworkElement _potWorkspace = null!;
    private const string PotAdminTitle = "联机管理";
    private FrameworkElement? _potAdministration;
    private void SetPotAdministration(bool allowed)
    {
        if (allowed == _potSections.Items.Contains(PotAdminTitle)) return;
        if (allowed) _potSections.Items.Add(PotAdminTitle);
        else
        {
            if (Equals(_potSections.SelectedItem, PotAdminTitle)) _potSections.SelectedIndex = 0;
            _potSections.Items.Remove(PotAdminTitle);
        }
    }
    private bool _showPots;
    private RoutePanel? _visibleRoomPanel;

    private void TrackVisiblePotRooms(RoutePanel? panel)
    {
        if (ReferenceEquals(_visibleRoomPanel, panel)) return;
        _visibleRoomPanel?.CancelRoomRead();
        _visibleRoomPanel = panel;
        RefreshVisiblePotRooms();
    }

    private void RefreshVisiblePotRooms()
    {
        if (_activity is { } activity) _visibleRoomPanel?.RefreshVisibleRooms(activity.Token);
        if (ViewingPotHistory) UpdatePotHistoryScope(visible: true);
    }

    internal void SelectPots(bool show)
    {
        if (_showPots == show) return;
        _showPots = show;
        RenderRoleHeader();
        _potSections.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _sections.Visibility = _defaultRoom.Visibility = _status.Visibility = _launchSpacing.Visibility =
            show ? Visibility.Collapsed : Visibility.Visible;
        if (!show)
        {
            UpdatePotHistoryScope(visible: false);
            OpenSection();
            return;
        }
        UpdateScheduleSubscription();
        UpdateRideHistorySubscription();
        UpdatePotSection();
    }
    private readonly TextBlock _potInfo = Text("", "TextSecondary"), _seatInfo = Text("", "TextSecondary");
    private bool CanDebugGuest(string id) =>
        BoundRole is { } seat && !BindingConflict && _getAccess() is CoopPresenceAccess access &&
        access.ReadRoleSettings(seat.Selection) is { } role && role.LocalAccountId == id &&
        // A manual seat probe runs only the signed solo routes, independently of
        // scheduled BGI dispatch. Do not change the saved guest mode to test.
        (!role.Main || !string.IsNullOrEmpty(role.StandbyGroupName)) &&
        (_launchSettings.IndependentGuest(id) || !role.Main && SupportsCapability(LightEngine, GuestDispatch.V2));

    private static IDesktopTaskModule? LightEngine => DesktopPlugins.GetActive("game-automation") as IDesktopTaskModule;
    private static RunRoutesV1? Executor(IDesktopTaskModule? engine) =>
        (engine as IServiceProvider)?.GetService(typeof(RunRoutesV1)) as RunRoutesV1;

    private static bool SupportsCapability(IDesktopTaskModule? engine, string capability) =>
        (engine as IServiceProvider)?.GetService(typeof(Func<string, bool>)) is Func<string, bool> supports && supports(capability);

    private FrameworkElement BuildPotWorkspace()
    {
        _potSections.SetResourceReference(StyleProperty, "GlassListBox");
        AutomationProperties.SetName(_potSections, "联机盗罐功能");
        System.Windows.Input.KeyboardNavigation.SetTabNavigation(_potSections, System.Windows.Input.KeyboardNavigationMode.Once);
        _potSections.SelectionChanged += (_, _) =>
        {
            if (!_showPots) return;
            if (Equals(_potSections.SelectedItem, PotAdminTitle)) _roomSettings.Refresh(force: true);
            UpdatePotSection();
        };
        _potTitle.FontSize = 17;
        _potTitle.FontWeight = FontWeights.SemiBold;
        return new ScrollViewer
        {
            Content = SectionContent(_potTitle, _potInfo, _potGamePicker, _potContent),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
    }

    private void RenderGuestMenu(bool eligible, bool main)
    {
        var id = SelectedAccountId;
        bool light = eligible && id != null && _launchSettings.IndependentGuest(id);
        _departureLabel.Text = main && light ? "大号发车前游戏处理" : "发车前游戏处理";
        _departure.Visibility = light && !main ? Visibility.Collapsed : Visibility.Visible;
        bool supported = light && LightEngine is { } engine && SupportsCapability(engine, GuestDispatch.Script) &&
            SupportsCapability(engine, GuestDispatch.RestartScript);
        _restartGuest.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        _restartGuestHint.Visibility = light ? Visibility.Visible : Visibility.Collapsed;
        _restartGuest.Tag = (id, main);
        _restartGuest.IsChecked = light && _launchSettings.RestartGuest(id!, main);
        _restartGuestHint.Text = supported
            ? "仅在正式占位时生效。请先在「占位调试」绑定原神位置。未运行时直接启动。"
            : "小号占位发车前重启原神需更新并启用执行器 1.0.301 或更高版本。当前沿用原有接管方式。";
    }

    private void SaveGuestRestart()
    {
        if (_restartGuest.Visibility != Visibility.Visible || _restartGuest.Tag is not (string id, bool main) ||
            SelectedAccountId != id || !_launchSettings.IndependentGuest(id)) return;
        try
        {
            _launchSettings.SaveGuestRestart(id, main, _restartGuest.IsChecked == true);
            _closeGameSettingStatus.Text = "已保存当前会话的小号占位发车设置。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _restartGuest.IsChecked = _launchSettings.RestartGuest(id, main);
            _closeGameSettingStatus.Text = "暂时无法保存发车设置。";
        }
    }

    private void UpdatePotSection()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(UpdatePotSection);
            return;
        }
        bool pots = _activity != null && _showPots;
        bool debug = _activity != null && !_showPots && _sections.SelectedIndex == DebugPage;
        var account = SelectedAccountId;
        bool guest = debug && account != null && CanDebugGuest(account);
        var engine = LightEngine;
        bool ready = Executor(engine) != null;
        bool log = pots && PotLogSelected;
        bool history = ViewingPotHistory;
        bool administration = pots && Equals(_potSections.SelectedItem, PotAdminTitle);
        bool configure = pots && _potSections.SelectedIndex == (int)RoutePanel.Page.Configuration;
        if (pots)
        {
            var content = administration ? (_potAdministration ??= Section("联机管理",
                "狗粮和盗罐共用管理员权限。可管理队伍、私人房间、账号权限及冻结记录，也可预约禁止联机。",
                _roomSettings.BuildAdminActions())) :
                history ? (_potHistoryWorkspace ??= BuildPotHistoryWorkspace()) :
                log ? _workspaces[LogPage] : _potWorkspace;
            ShowWorkspace(content);
            _potTitle.Text = _potSections.SelectedItem as string ?? "";
            _potTitle.Visibility = _potSections.SelectedIndex == (int)RoutePanel.Page.Match && ready && account != null
                ? Visibility.Collapsed : Visibility.Visible;
        }
        _potGamePicker.SetAccount(configure && ready ? account : null);
        _scheduleGamePicker.SetAccount(guest && ready ? account : null);
        var panel = account != null && (pots && !log && !history && !administration || guest) ? PanelFor(account, guest) : null;
        if (pots && panel != null) panel.SelectPage((RoutePanel.Page)_potSections.SelectedIndex);
        _potContent.Content = pots ? panel : null;
        _seatDebug.Content = guest ? panel : null;
        _potContent.Visibility = pots && panel != null && (ready || panel.Busy) ? Visibility.Visible : Visibility.Collapsed;
        _seatDebug.Visibility = guest && (ready || panel?.Busy == true) ? Visibility.Visible : Visibility.Collapsed;
        bool showsRooms = pots && ready && _potSections.SelectedIndex is (int)RoutePanel.Page.Match or (int)RoutePanel.Page.Rooms;
        if (!showsRooms || panel == null) TrackVisiblePotRooms(null);
        UpdatePotHistoryScope(history);
        if (history || administration) return;
        if (log) { RefreshEvents(); return; }
        if (!pots && !debug) return;
        var info = pots ? _potInfo : _seatInfo;
        info.Text = account == null ? "请先选择本机会话。" :
            !ready ? "请在模块仓库安装并启用轻量化BGI执行器。" :
            debug && !guest ? "请在「角色与配置组」中为当前角色选择轻量执行器并保存。" :
            guest ? "使用轻量执行器验证当前会话，不改变已保存的占位方式。请先关闭当前会话的 BetterGI。" : "";
        info.Visibility = info.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!ready || panel == null) return;
        try
        {
            panel.SetScreenshotSupport(SupportsCapability(engine, Job.DebugScreenshots),
                SupportsCapability(engine, Job.DebugScreenshotPaths));
            if (!panel.Busy) panel.SetRole(ReadRouteRole(account!));
            if (configure && !panel.Busy && _getAccess() is CoopPresenceAccess access)
                panel.BindPotImages(ModuleMessaging.ProfileKey, uid => CoopDogfoodPlugin.ReadPotNickname(access, uid));
            if (showsRooms) TrackVisiblePotRooms(panel);
        }
        catch (Exception error)
        {
            panel.SetRole(null);
            info.Visibility = Visibility.Visible;
            info.Text = "暂时无法读取角色，请检查登录状态和会话绑定。";
            ApplicationLog.Write("app", $"feature=coop_dogfood phase=route_roles error={error.GetType().Name}");
        }
    }

    private RouteRole? ReadRouteRole(string id)
    {
        if (_getAccess() is not CoopPresenceAccess access ||
            CoopRideLaunch.LocalAccounts().SingleOrDefault(a => a.Id == id) is not { } account) return null;
        var candidates = access.ConfiguredSeats().Select(s => (s.Selection, Role: access.ReadRoleSettings(s.Selection)))
            .Where(x => x.Role?.LocalAccountId == id).Take(2).ToArray();
        if (candidates.Length != 1 || candidates[0].Role is not { } role) return null;
        var config = GameSettings.Read(ModuleMessaging.ProfileKey).GetValueOrDefault(id) ?? new GameConfig();
        return new(account.Id, account.UserName, role.Name, role.Uid,
            CoopRoleImage.Preview(access.ReadRoleImage(candidates[0].Selection)),
            config.Avatar, config.TeamName, config.Routes, config.Room);
    }

    private void SavePotJobs(Dictionary<string, Job> jobs, string room)
    {
        var profile = ModuleMessaging.ProfileKey;
        if (LightEngine == null || jobs.Count != 1 || !PotRoutes.ValidQueue(jobs) ||
            SelectedAccountId is not { } current || !jobs.TryGetValue(current, out var selected) ||
            ReadRouteRole(current)?.Uid != selected.Self) throw new InvalidOperationException();
        GameSettings.Update(profile, map =>
        {
            foreach (var (id, job) in jobs)
                map[id] = (map.GetValueOrDefault(id) ?? new GameConfig()) with
                    { Avatar = job.Avatar, TeamName = job.TeamName, Routes = job.Routes, Room = room };
        });
    }

    internal Task<(bool, string)> OnlineAsync(string id, Func<bool> authorized, CancellationToken ct)
    {
        if (!authorized() || LightEngine == null) return Task.FromResult((false, "请检查账号授权和轻量化BGI执行器。"));
        var role = ReadRouteRole(id);
        if (role?.Routes is not { } routes || !PotRoutes.Valid(routes))
            return Task.FromResult((false, "请先在联机盗罐保存该会话的路线。"));
        var panel = PanelFor(id, false);
        if (panel.Busy) return Task.FromResult((false, "该会话的盗罐任务正在运行。"));
        var job = new Job("", 0, "", role.Uid, "", [], PotRoutes.AvatarKey(role.Avatar), routes, null,
            TeamName: role.TeamName, Rotation: true);
        if (!PotRoutes.ValidQueue(new Dictionary<string, Job> { [id] = job }))
            return Task.FromResult((false, "请核对本会话的角色 UID、队伍名和出战角色名。"));
        panel.SetRole(role);
        var profile = ModuleMessaging.ProfileKey;
        return panel.ScheduleAsync(id, async (report, token) =>
        {
            bool Current() => authorized() && ModuleMessaging.ProfileKey == profile;
            PotRoom? room = null;
            if (role.Room != "")
            {
                var list = await _roomSettingsApi.RoomsAsync(new { version = 2, op = "rooms", uid = role.Uid, routes }, token);
                room = list.Single(r => r.Id == role.Room && r.Roster.Contains(role.Uid) && r.Routes.SequenceEqual(routes));
            }
            if (!Current()) throw new OperationCanceledException();
            await RunRoutesAsync(panel, new() { [id] = job }, (_, message) => report(message), token, Current, room);
        }, ct);
    }

    private sealed class JobLocks : Stack<IDisposable>, IDisposable
    {
        public void Add(IDisposable item) => Push(item);
        public void Dispose() { while (TryPop(out var item)) item.Dispose(); }
    }

    private async Task RunRoutesAsync(RoutePanel sender, Dictionary<string, Job> jobs, Action<string, string> progress, CancellationToken ct,
        Func<bool>? authorization = null, PotRoom? scheduledRoom = null)
    {
        var engine = LightEngine;
        if (Executor(engine) is not { } execute || _getAccess() is not CoopPresenceAccess access ||
            jobs.Count != 1 || authorization == null && jobs.Keys.Single() != SelectedAccountId) throw new InvalidOperationException();
        if (_routePanels.Values.Any(p => p != sender && p.ActiveAccounts.Any(jobs.ContainsKey)))
            throw new RouteConflictException();
        var profile = ModuleMessaging.ProfileKey;
        var first = jobs.Values.First();
        PotRoom? room = authorization == null ? sender.SelectedRoom : scheduledRoom;
        if (!first.Solo && !SupportsCapability(engine, PotRoutes.RotationV2)) throw new NotSupportedException();
        if (first.FileRoute != null && !SupportsCapability(engine, Job.FileRouteCapability)) throw new NotSupportedException();
        if (first.ExitOnly && !SupportsCapability(engine, PotRoutes.ExitProbe)) throw new NotSupportedException();
        if (first.SaveScreenshots && !first.Solo) throw new InvalidOperationException();
        if (first.SaveScreenshots && !SupportsCapability(engine, Job.DebugScreenshots))
        {
            var error = new NotSupportedException();
            error.Data["SoulLink.GameAutomation.UserMessage"] = RoutePanel.ScreenshotsUnavailable;
            throw error;
        }
        if (first.Solo ? !PotRoutes.ValidGroup(jobs) : !PotRoutes.ValidQueue(jobs)) throw new InvalidOperationException();
        if (first.Solo && (SelectedAccountId is not { } id || !jobs.ContainsKey(id) ||
            first.TestGuest && !CanDebugGuest(id)))
            throw new InvalidOperationException();
        using var activeJobs = new JobLocks();
        foreach (var account in jobs.Keys.Order(StringComparer.Ordinal))
            activeJobs.Add(await _launchSettings.Standby.For(account).DispatchAsync(ct));
        var roster = access.ConfiguredSeats().Select(s => (s.Selection, Role: access.ReadRoleSettings(s.Selection)))
            .Where(x => x.Role != null).ToLookup(x => x.Role!.LocalAccountId);
        var bound = jobs.Select(p => (Binding: roster[p.Key].Single(), Id: p.Key, Uid: p.Value.Self)).ToArray();
        bool Current() => !ct.IsCancellationRequested && (authorization?.Invoke() ?? true) && ReferenceEquals(engine, LightEngine) &&
            ModuleMessaging.ProfileKey == profile && bound.All(b =>
                access.ReadRoleSettings(b.Binding.Selection) is { } role && role.LocalAccountId == b.Id && role.Uid == b.Uid);
        if (!Current()) throw new InvalidOperationException();
        foreach (var item in bound)
            activeJobs.Add(CoopExecutorActivity.Observe(engine!, item.Id, item.Binding.Selection.Seat,
                first.Solo ? CoopExecutorActivity.Solo : CoopExecutorActivity.Pots, first.TestGuest));
        if (!first.Solo && authorization == null) SavePotJobs(jobs, room?.Id ?? "");
        if (first.Solo)
        {
            await execute(JsonSerializer.Serialize(jobs), progress, _launchSettings.Queue.WaitForGameAsync, Current, ct);
            return;
        }
        if ((engine as IServiceProvider)?.GetService(typeof(RunMatchedV1)) is not RunMatchedV1 matched ||
            RemoteLink.CoopOwnerSession is not { } session)
        {
            foreach (var key in jobs.Keys) progress(key, "请登录 SoulLink 并更新轻量化BGI执行器。");
            throw new InvalidOperationException();
        }
        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Match traffic never contains nickname images. Resolve the peers anew
        // after each assignment, including a host rotation or regroup.
        Task ExecuteRound(string id, string payload, Action<string> report, Func<CancellationToken, Task<IDisposable>> dispatch,
            Func<bool> authorized, Func<string, CancellationToken, Task> meet, CancellationToken token)
        {
            if (!authorized() || !Current()) throw new OperationCanceledException();
            var round = JsonSerializer.Deserialize<Job>(payload) ?? throw new InvalidOperationException();
            if (!jobs.TryGetValue(id, out var mine) || round.Self != mine.Self) throw new InvalidOperationException();
            var images = new PotRoleImages(profile, uid => CoopDogfoodPlugin.ReadPotNickname(access, uid));
            var prepared = images.Attach(round);
            if (prepared.PotRoleImages != null && !SupportsCapability(engine, PotRoutes.RoleImagesV1))
            {
                var error = new NotSupportedException();
                error.Data["SoulLink.GameAutomation.UserMessage"] = PotRoleImages.UpdateRequired;
                throw error;
            }
            return matched(id, JsonSerializer.Serialize(prepared), report, dispatch, authorized, meet, token);
        }
        async Task Enter(string account, Job job)
        {
            try
            {
                if (SupportsCapability(engine, PotRoutes.SnapshotV2))
                {
                    try
                    {
                        var data = ModuleMessaging.ModuleData("coop-pots", PotRoutes.SnapshotV2, account);
                        var routes = JsonSerializer.Deserialize<Dictionary<string,byte[]>>(data);
                        if (routes != null && PotRoutes.ReviewedSlRoutes(routes, job.Routes))
                            job = job with { PotRoutesV2 = true };
                        else progress(account, "SL 路线有自定义改动，在线匹配使用旧版路线。");
                    }
                    catch (NotSupportedException) { progress(account, "联机罐子模块尚未支持 SL 路线，使用旧版路线。"); }
                }
                await _roomSettingsApi.MatchAsync(session, account, job, room, room?.Invites?.GetValueOrDefault(job.Self), ExecuteRound, _launchSettings.Queue.WaitForGameAsync,
                    () => Current() && !group.IsCancellationRequested, message => progress(account, message), group.Token);
                progress(account, "完成");
            }
            catch (Exception ex)
            {
                CoopModuleActivity.Write(account, bound.Single().Binding.Selection.Seat, CoopExecutorActivity.PotsAction,
                    ct.IsCancellationRequested ? "已停止" : "匹配或轮换未完成", CoopRoomSettingsApi.PotDiagnostic(ex));
                group.Cancel();
                throw;
            }
        }
        await Task.WhenAll(jobs.Select(p => Enter(p.Key, p.Value)));
    }
}
