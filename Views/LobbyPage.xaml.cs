using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    /// <summary>
    /// 联机大厅。
    ///
    /// ★ 只有私人房间（无固定房间、无公共池）：
    ///   · 私人房   —— 一个房间，满 2-4 人发车（建房时可选）
    ///   · 私人·大小号 —— 一对房间（大号房 + 小号房），各自满 2-4 人发车
    ///
    /// 房间码 = 通行证，不对外展示（只有创建者能看到）。
    /// 身份 = Windows 账号名，不需要登录。
    /// </summary>
    public partial class LobbyPage : UserControl
    {
        private readonly LobbyAccount _me;
        private readonly List<LobbyRoom> _rooms = new();
        private LobbyRoom? _selected;
        private readonly DesktopPageRefresh _roomList = new("LobbyPage", 5);
        private CancellationTokenSource? _pageActivity;
        private bool _pageActive;
        private SoulLink.Plugins.ISoulLinkDesktopPlugin? _mojanViewPlugin;
        private bool _mojanViewActive;
        private SoulLink.Plugins.ISoulLinkDesktopPlugin? _coopViewPlugin;
        private bool _coopViewActive;
        private sealed record LobbyEntry(string Module, string Key, string Title);
        private readonly Dictionary<LobbyEntry, ToggleButton> _extraTabs = new();
        private LobbyEntry? _selectedEntry;

        private void ManageLobbyModules_Click(object sender, RoutedEventArgs e)
            => (Window.GetWindow(this) as MainWindow)?.NavigateTo("plugins");

        private void RefreshLobbyTabs()
        {
            var entries = new List<LobbyEntry>();
            foreach (var provider in DesktopPlugins.ActiveLobbyTabs())
            {
                try
                {
                    foreach (var pair in provider.LobbyTabs.Take(12))
                        if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value) &&
                            DesktopPlugins.Successor(provider.Id, pair.Key) == null)
                            entries.Add(new(provider.Id, pair.Key, pair.Value));
                }
                catch (Exception ex) { App.AppendErrorLog("LobbyPage.Tabs", ex); }
            }
            if (_selectedEntry is { } previous && !entries.Contains(previous) &&
                DesktopPlugins.Successor(previous.Module, previous.Key) is { } successor)
                _selectedEntry = entries.FirstOrDefault(e => e.Module == successor.Id && e.Key == previous.Key);
            foreach (var old in _extraTabs.Keys.Except(entries).ToArray())
            {
                var button = _extraTabs[old];
                button.Click -= LobbySection_Click;
                LobbyTabs.Children.Remove(button);
                _extraTabs.Remove(old);
            }
            foreach (var entry in entries)
            {
                if (_extraTabs.ContainsKey(entry)) continue;
                var button = new ToggleButton { Content = entry.Title, Tag = entry, CommandParameter = FindResource("PotGlyph") };
                button.SetResourceReference(StyleProperty, "LobbyTab");
                button.Click += LobbySection_Click;
                _extraTabs.Add(entry, button);
                LobbyTabs.Children.Add(button);
            }
        }

        private void SelectExtraTab(LobbyEntry? entry)
        {
            _selectedEntry = entry;
            foreach (var pair in _extraTabs) pair.Value.IsChecked = pair.Key == entry;
        }
        internal static volatile ICoopWaitRoomAccess? CoopWaitRoomAccess;
        private static CoopPresenceAccess? _activeCoopWaitRoomAccess;

        internal static CoopPresenceAccess StartCoopWaitRoomAccess() =>
            throw new InvalidOperationException("请在模块仓库更新 SoulLink-联机狗粮，以使用当前主程序的发车接口。");

        internal static CoopPresenceAccess StartCoopWaitRoomAccess(ICoopRideRules rules)
        {
            var access = new CoopPresenceAccess(AppIdentity.DataDir, rules);
            Volatile.Write(ref _activeCoopWaitRoomAccess, access);
            return access;
        }

        internal static void StopCoopWaitRoomAccess(CoopPresenceAccess access)
        {
            Interlocked.CompareExchange(ref _activeCoopWaitRoomAccess, null, access);
            access.Dispose();
        }

        internal static ICoopWaitRoomAccess ResolveCoopWaitRoomAccess() => CoopWaitRoomAccess ??
            Volatile.Read(ref _activeCoopWaitRoomAccess) ?? throw new InvalidOperationException("SoulLink-联机狗粮模块尚未启动。");
        private int _roomLoadsInFlight;
        private int _roomListRequest;

        private string SelectedSession => (SessionChoice.SelectedItem as ComboBoxItem)?.Tag as string ?? _me.UserName;

        private void RefreshSessions(object sender, EventArgs e) =>
            JoinRoomWindow.FillUsers(SessionChoice, SelectedSession, queryIfEmpty: false);

        private void LobbyLayoutChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged) return;
            bool stacked = e.NewSize.Width < 710;
            ListWidth.Width = new GridLength(stacked ? 1 : .86, GridUnitType.Star);
            ListGap.Width = new GridLength(stacked ? 0 : 16);
            DetailsWidth.Width = stacked ? new GridLength(0) : new GridLength(1.5, GridUnitType.Star);
            Grid.SetRow(DetailsCard, stacked ? 1 : 0);
            Grid.SetColumn(DetailsCard, stacked ? 0 : 2);
            Grid.SetRow(DetailsWave, stacked ? 1 : 0);
            Grid.SetColumn(DetailsWave, stacked ? 0 : 2);
            DetailsCard.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness();
        }

        public LobbyPage()
        {
            InitializeComponent();

            // 没有登录、没有管理员：身份就是当前 Windows 账号名
            string user = Environment.UserName;
            JoinRoomWindow.FillUsers(SessionChoice, user, queryIfEmpty: false);
            ResetDetail();
            _me = new LobbyAccount
            {
                UserName = user,
                NickName = user,
                Role = UserRole.Member
            };

            // 服务端地址从配置读（空 = 未配置，不发任何请求）
            LobbyApi.LoadFromConfig();
            UpdateServerText();

            // 订阅连接状态（指示灯）
            LobbyConnection.Instance.StateChanged += OnConnStateChanged;
            UpdateConnIndicator(LobbyConnection.Instance.State, LobbyConnection.Instance.LastError);

            Unloaded += (_, __) =>
            {
                DesktopPlugins.Changed -= RefreshModuleAvailability;
                LobbyConnection.Instance.StateChanged -= OnConnStateChanged;
                OnPageDeactivated();
                DetachMojanLobby();
                DetachCoopLobby();
                LobbyConnection.Instance.StopRoomHeartbeat();
            };
            Loaded += (_, __) =>
            {
                DesktopPlugins.Changed += RefreshModuleAvailability;
                RefreshModuleAvailability();
            };

            if (_rooms.Count == 0)
                DetailPanel.Children.Add(new TextBlock
                {
                    Text = "还没有房间。点右上角「新建房间」创建你自己的。",
                    FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                    Foreground = UiBrush.Get("TextMuted")
                });
        }

        private static Image EmptyArt(string name, double height)
        {
            var image = new Image { Height = height, Width = height * 1.18 };
            image.SetResourceReference(StyleProperty, "MoonEmptyArt");
            image.SetResourceReference(Image.SourceProperty, "MoonArt." + name);
            return image;
        }

        /// <summary>
        /// 打开大厅时立即拉取一次房间列表，以同一次请求验证连接。
        /// </summary>
        public void OnPageActivated()
        {
            if (_pageActive) return;
            _pageActive = true;
            RefreshModuleAvailability();
        }

        private void ActivateSoulLinkLobby()
        {
            if (_pageActivity != null) return;
            LobbyApi.LoadFromConfig();
            _pageActivity = new CancellationTokenSource();
            LobbyConnection.Instance.BeginConnectionCheck();
            StartPolling();
            _ = ReloadAsync(_pageActivity.Token);
        }

        /// <summary>离开或隐藏大厅时取消待完成的列表请求，只保留在线座位所需的心跳。</summary>
        public void OnPageDeactivated()
        {
            _pageActive = false;
            DeactivateSoulLinkLobby();
            DeactivateMojanLobby();
            DeactivateCoopLobby();
        }

        private void DeactivateSoulLinkLobby()
        {
            StopPolling();
            _pageActivity?.Cancel();
            _pageActivity?.Dispose();
            _pageActivity = null;
        }

        private void RefreshModuleAvailability()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshModuleAvailability);
                return;
            }

            var plugin = DesktopPlugins.Mojan;
            if (_mojanViewPlugin != null && !ReferenceEquals(_mojanViewPlugin, plugin))
                DetachMojanLobby();

            bool replacing = plugin == null && DesktopPlugins.IsReplacing && DesktopPlugins.IsSignedIn;
            MojanTab.Visibility = plugin != null || replacing ? Visibility.Visible : Visibility.Collapsed;
            var coop = DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId);
            RefreshLobbyTabs();
            if (_coopViewPlugin != null && !ReferenceEquals(_coopViewPlugin, DesktopPlugins.GetActive(_coopViewPlugin.Id)))
                DetachCoopLobby();
            bool replacingCoop = coop == null && DesktopPlugins.IsReplacingModule(DesktopPlugins.CoopDogfoodId) && DesktopPlugins.IsSignedIn;
            CoopWaitRoomTab.Visibility = coop != null || replacingCoop ? Visibility.Visible : Visibility.Collapsed;
            if (_selectedEntry is { } entry && _extraTabs.ContainsKey(entry) &&
                DesktopPlugins.GetActive(entry.Module) is SoulLink.Plugins.IDesktopLobbyTabs provider)
                ShowCoopWaitRoom(provider, entry: entry);
            else if (CoopWaitRoomTab.IsChecked == true && CoopWaitRoomTab.Visibility == Visibility.Visible)
                ShowCoopWaitRoom(coop, replacingCoop);
            else if (MojanTab.IsChecked == true)
                ShowLobby(plugin, replacing);
            else
                ShowLobby(null);
        }

        private void ActivateMojanLobby(SoulLink.Plugins.ISoulLinkDesktopPlugin plugin)
        {
            if (_mojanViewActive) return;
            try
            {
                if (!ReferenceEquals(_mojanViewPlugin, plugin))
                {
                    MojanHostView.Content = DesktopPlugins.CreateMojanLobbyView(plugin);
                    _mojanViewPlugin = plugin;
                }

                _mojanViewActive = true;
                plugin.SetLobbyViewActive((FrameworkElement)MojanHostView.Content, true);
            }
            catch (Exception ex)
            {
                DetachMojanLobby();
                MojanHostView.Content = CreateMojanStatus("无法打开莫酱大厅。");
                App.AppendErrorLog("LobbyPage.ActivateMojan", ex);
            }
        }

        private void DeactivateMojanLobby()
        {
            if (!_mojanViewActive) return;
            _mojanViewActive = false;
            try
            {
                if (MojanHostView.Content is FrameworkElement view)
                    _mojanViewPlugin?.SetLobbyViewActive(view, false);
            }
            catch (Exception ex) { App.AppendErrorLog("LobbyPage.DeactivateMojan", ex); }
        }

        private void DetachMojanLobby()
        {
            DeactivateMojanLobby();
            MojanHostView.Content = null;
            _mojanViewPlugin = null;
        }

        internal bool OpenMojanModule()
        {
            if (!_pageActive || DesktopPlugins.Mojan is not { } plugin) return false;
            ShowLobby(plugin);
            return _mojanViewActive && ReferenceEquals(_mojanViewPlugin, plugin);
        }

        internal bool OpenCoopDogfoodModule()
        {
            if (!_pageActive || DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId) is not { } plugin) return false;
            ShowCoopWaitRoom(plugin);
            return _coopViewActive && ReferenceEquals(_coopViewPlugin, plugin);
        }

        private void LobbySection_Click(object sender, RoutedEventArgs e)
            => SelectLobbySection((ToggleButton)sender);

        internal void SelectLobbySection(ToggleButton tab)
        {
            if (tab.Tag is LobbyEntry entry && _extraTabs.ContainsKey(entry) &&
                DesktopPlugins.GetActive(entry.Module) is SoulLink.Plugins.IDesktopLobbyTabs provider)
            {
                ShowCoopWaitRoom(provider, entry: entry);
                return;
            }
            if (ReferenceEquals(tab, CoopWaitRoomTab) && CoopWaitRoomTab.Visibility == Visibility.Visible)
            {
                var coop = DesktopPlugins.GetActive(DesktopPlugins.CoopDogfoodId);
                ShowCoopWaitRoom(coop, replacing: coop == null);
                return;
            }
            if (!ReferenceEquals(tab, MojanTab))
            {
                ShowLobby(null);
                return;
            }

            var plugin = DesktopPlugins.Mojan;
            ShowLobby(plugin, plugin == null && DesktopPlugins.IsReplacing && DesktopPlugins.IsSignedIn);
        }

        private void ShowLobby(SoulLink.Plugins.ISoulLinkDesktopPlugin? plugin, bool replacing = false)
        {
            SelectExtraTab(null);
            CoopWaitRoomTab.IsChecked = false;
            CoopWaitRoomView.Visibility = Visibility.Collapsed;
            DeactivateCoopLobby();
            bool showMojan = plugin != null || replacing;
            MojanTab.IsChecked = showMojan;
            SoulLinkTab.IsChecked = !showMojan;
            MojanHostView.Visibility = showMojan ? Visibility.Visible : Visibility.Collapsed;
            SoulLinkLobby.Visibility = showMojan ? Visibility.Collapsed : Visibility.Visible;
            if (replacing)
                MojanHostView.Content ??= CreateMojanStatus("正在切换莫酱插件版本…");
            else if (_mojanViewPlugin == null)
                MojanHostView.Content = null;

            if (!_pageActive) return;
            if (showMojan)
            {
                DeactivateSoulLinkLobby();
                if (plugin != null) ActivateMojanLobby(plugin);
            }
            else
            {
                DeactivateMojanLobby();
                ActivateSoulLinkLobby();
            }
        }

        private void ShowCoopWaitRoom(SoulLink.Plugins.ISoulLinkDesktopPlugin? plugin, bool replacing = false,
            LobbyEntry? entry = null)
        {
            SelectExtraTab(entry);
            SoulLinkTab.IsChecked = false;
            MojanTab.IsChecked = false;
            CoopWaitRoomTab.IsChecked = entry == null;
            SoulLinkLobby.Visibility = Visibility.Collapsed;
            MojanHostView.Visibility = Visibility.Collapsed;
            CoopWaitRoomView.Visibility = Visibility.Visible;
            if (!_pageActive) return;

            DeactivateSoulLinkLobby();
            DeactivateMojanLobby();
            if (replacing)
            {
                CoopWaitRoomView.Content ??= CreateMojanStatus("正在切换 SoulLink-联机狗粮模块版本…");
                return;
            }
            if (plugin == null) return;
            try
            {
                if (!ReferenceEquals(_coopViewPlugin, plugin))
                {
                    DetachCoopLobby();
                    CoopWaitRoomView.Content = DesktopPlugins.CreateModuleView(plugin);
                    _coopViewPlugin = plugin;
                }
                if (plugin is SoulLink.Plugins.IDesktopLobbyTabs tabs)
                    tabs.SelectLobbyTab((FrameworkElement)CoopWaitRoomView.Content, entry?.Key);
                if (_coopViewActive) return;
                _coopViewActive = true;
                plugin.SetLobbyViewActive((FrameworkElement)CoopWaitRoomView.Content, true);
            }
            catch (Exception ex)
            {
                DetachCoopLobby();
                CoopWaitRoomView.Content = CreateMojanStatus(ex.GetBaseException() is TypeLoadException or MissingMemberException
                    ? "联机模块与当前主程序接口不兼容。请检查主程序和模块更新后重试。"
                    : "无法打开 SoulLink-联机狗粮模块。");
                App.AppendErrorLog("LobbyPage.ActivateCoopDogfood", ex);
            }
        }

        private void DeactivateCoopLobby()
        {
            if (!_coopViewActive) return;
            _coopViewActive = false;
            try
            {
                if (CoopWaitRoomView.Content is FrameworkElement view)
                    _coopViewPlugin?.SetLobbyViewActive(view, false);
            }
            catch (Exception ex) { App.AppendErrorLog("LobbyPage.DeactivateCoopDogfood", ex); }
        }

        private void DetachCoopLobby()
        {
            DeactivateCoopLobby();
            CoopWaitRoomView.Content = null;
            _coopViewPlugin = null;
        }

        private static TextBlock CreateMojanStatus(string text) => new()
        {
            Text = text,
            Foreground = UiBrush.Get("TextMuted"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // Room-list display only. Seat heartbeat and the module lifecycle are independent.
        private void StartPolling()
        {
            if (LobbyApi.HasServer) _roomList.Update(DesktopPageRefresh.For(Window.GetWindow(this)), RefreshRoomList);
        }

        internal void SetListDisplay(DesktopDisplay display)
        {
            if (_pageActivity == null || !LobbyApi.HasServer) return;
            if (_roomList.Update(display, RefreshRoomList)) RefreshRoomList();
        }

        private async void RefreshRoomList()
        {
            if (_pageActivity == null || _roomLoadsInFlight != 0) return;
            try { await ReloadAsync(_pageActivity.Token).ConfigureAwait(true); }
            catch (Exception ex) { App.AppendErrorLog("LobbyPage.Refresh", ex); }
        }

        private void StopPolling() => _roomList.Update(DesktopDisplay.Hidden, RefreshRoomList);

        private static bool IsLocalAdmin(string user)
        {
            try
            {
                var admin = Environment.GetEnvironmentVariable("SOULLINK_LOBBY_ADMIN");
                if (!string.IsNullOrWhiteSpace(admin))
                    return admin.Split(',').Any(x =>
                        string.Equals(x.Trim(), user, StringComparison.OrdinalIgnoreCase));
                return string.Equals(user, "lummy", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>外部切入本页。</summary>
        public void Refresh()
        {
            if (_pageActivity != null && _roomLoadsInFlight == 0)
                _ = ReloadAsync(_pageActivity.Token);
            if (_selected != null) RenderDetail(_selected);
        }        // ══════════ 数据同步 ══════════

        /// <summary>
        /// 从服务器拉取房间列表。
        /// ★ 改成调用 HTTP API，不再读本地 JSON。
        /// </summary>
        private async Task<bool> LoadRoomsAsync(CancellationToken ct)
        {
            string address = LobbyApi.BaseUrl;
            int request = ++_roomListRequest;
            _roomLoadsInFlight++;
            try
            {
                var (ok, msg, list) = await LobbyApi.ListRoomsAsync(ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested || request != _roomListRequest || address != LobbyApi.BaseUrl)
                    return false;

                LobbyConnection.Instance.ReportRoomList(ok, list);
                if (!ok)
                {
                    // ★ 未配置服务器地址：不显示"连不上"报错，静默提示去设置地址。
                    ResetDetail();
                    if (!LobbyApi.HasServer)
                    {
                        SubText.Text = "";
                        _rooms.Clear();
                        RoomList.Children.Clear();
                        RoomList.Children.Add(new Border
                        {
                            Padding = new Thickness(0, 40, 0, 0),
                            Child = new TextBlock
                            {
                                Text = "尚未配置服务器。\n\n请到设置中填写联机地址。",
                                FontSize = 12,
                                Foreground = UiBrush.Get("TextMuted"),
                                HorizontalAlignment = HorizontalAlignment.Center,
                                TextAlignment = TextAlignment.Center,
                                TextWrapping = TextWrapping.Wrap,
                                LineHeight = 22
                            }
                        });
                        return false;
                    }

                    SubText.Text = "连不上服务器：" + msg;
                    _rooms.Clear();
                    RoomList.Children.Clear();
                    RoomList.Children.Add(new Border
                    {
                        Padding = new Thickness(0, 40, 0, 0),
                        Child = new TextBlock
                        {
                            // ★ 不打印实际地址：可能是内置默认值，不该让用户看到。
                            //   用户自己填过地址时，那个值在「服务器」对话框里能看到。
                            Text = "连不上服务器。\n\n" + msg
                                 + "\n\n可在设置中修改联机地址。",
                            FontSize = 12,
                            Foreground = UiBrush.Get("TextMuted"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap,
                            LineHeight = 22
                        }
                    });
                    return false;
                }

                _rooms.Clear();
                string myDevice = DeviceIdentity.Code;

                foreach (var dto in list)
                {
                    var r = new LobbyRoom
                    {
                        Id = dto.Id,
                        Code = dto.Code,
                        Title = dto.Title,
                        Kind = dto.Kind == 1 ? RoomKind.PrivatePair : RoomKind.PrivateFour,
                        OwnerId = dto.OwnerDevice,
                        OwnerName = dto.OwnerDevice == myDevice ? "我" : ShortDevice(dto.OwnerDevice),
                        Departed = dto.Departed,
                        PairId = dto.PairId,
                        PairRole = dto.PairRole,
                        DepartSize = dto.DepartSize
                    };

                    foreach (var s in dto.Seats)
                    {
                        r.Seats.Add(new RoomSeat
                        {
                            Index = s.Index,
                            UserId = s.DeviceCode,
                            DisplayName = s.DisplayName,
                            State = s.Online ? SeatState.Online : SeatState.Empty,
                            PoolName = s.RoleName
                        });
                    }
                    _rooms.Add(r);
                }

                return true;
            }
            catch (Exception ex)
            {
                SubText.Text = "加载失败：" + ex.Message;
                return false;
            }
            finally
            {
                _roomLoadsInFlight--;
            }
        }

        // ══════════ 连接状态 ══════════

        /// <summary>连接状态变化 → 更新指示灯。</summary>
        private bool _connTextClickBound;

        private void OnConnStateChanged(ConnState state, string error)
        {
            try
            {
                Dispatcher.InvokeAsync(() => UpdateConnIndicator(state, error));
            }
            catch { }
        }

        private void UpdateConnIndicator(ConnState state, string error)
        {
            try
            {
                if (ConnDot == null) return;

                string resource = state switch
                {
                    ConnState.Connected => "MintBrush",   // 绿
                    ConnState.Connecting => "AmberBrush",  // 黄
                    _ => "RoseBrush"                       // 红
                };

                ConnDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, resource);

                string text = state switch
                {
                    ConnState.Connected => "已连接",
                    ConnState.Connecting => "连接中…",
                    ConnState.Disconnected => "未连接",
                    _ => "未知"
                };

                if (state == ConnState.Disconnected && error.Length > 0)
                    text += "（" + error + "）";

                if (ConnText.Text != text) ConnText.Text = text;
                ConnText.SetResourceReference(TextBlock.ForegroundProperty, resource);
                ConnText.ToolTip = text;

                ConnDot.ToolTip = text;
            }
            catch { }
        }

        /// <summary>服务器地址完全不显示（只在设置里能改）。</summary>
        private void UpdateServerText()
        {
            try
            {
                if (ConnText != null) ConnText.ToolTip = "连接状态";
                if (ConnDot != null) ConnDot.ToolTip = "连接状态";
            }
            catch { }
        }

        /// <summary>修改服务器地址。</summary>
        private async void Server_Click(object sender, RoutedEventArgs e)
        {
            // ★ 不要用 LobbyApi.BaseUrl 预填：那会把生效地址暴露出来。
            //   只回填用户自己配置过的值（没配过就是空）。
            var dlg = new InputDialogWindow("服务器地址",
                "填服务端地址，例如 http://服务器地址:端口",
                LobbyApi.ConfiguredUrl);
            if (Window.GetWindow(this) is Window owner) dlg.Owner = owner;
            if (dlg.ShowDialog() != true) return;

            string url = (dlg.ResultText ?? "").Trim();
            if (url.Length == 0) return;
            if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                url = "http://" + url;

            LobbyApi.SaveToConfig(url);
            UpdateServerText();

            if (_pageActivity == null) return;
            _pageActivity.Cancel();
            _pageActivity.Dispose();
            _pageActivity = new CancellationTokenSource();
            LobbyConnection.Instance.BeginConnectionCheck();
            StartPolling();
            await ReloadAsync(_pageActivity.Token).ConfigureAwait(true);
        }

        /// <summary>设备码太长，显示后 6 位。</summary>
        private static string ShortDevice(string code)
        {
            if (string.IsNullOrEmpty(code)) return "未知";
            return code.Length <= 8 ? code : ("…" + code.Substring(code.Length - 6));
        }

        // ══════════ 渲染 ══════════

        private async Task ReloadAsync(CancellationToken ct = default)
        {
            if (!await LoadRoomsAsync(ct).ConfigureAwait(true)) return;
            RoomList.Children.Clear();

            string tag = TabFour.IsChecked == true ? "four"
                       : TabTwo.IsChecked == true ? "two" : "all";

            var list = _rooms.Where(r =>
                tag == "all"
                || (tag == "four" && r.Kind == RoomKind.PrivateFour)
                || (tag == "two" && r.Kind == RoomKind.PrivatePair)).ToList();

            if (!list.Any(x => x.Id == _selected?.Id))
                _selected = list.FirstOrDefault();
            SubText.Text = "0";
            SubText.ToolTip = null;
            if (list.Count == 0)
            {
                RoomList.Children.Add(EmptyArt("girl0", 114));
                var emptyNotice = new Border
                {
                    Child = new TextBlock
                    {
                        Text = "还没有房间。\n\n"
                             + "点右上角「新建房间」创建你自己的房间。\n"
                             + "或者点「输入房间码加入」。",
                        FontSize = 12,
                        Foreground = UiBrush.Get("TextMuted"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center,
                        LineHeight = 22
                    }
                };
                emptyNotice.SetResourceReference(Border.PaddingProperty, "MoonEmptyPadding");
                RoomList.Children.Add(emptyNotice);

                // 列表变空时，右侧详情也要跟着更新（房间可能被删了）
                RefreshDetailFromList();
                return;
            }

            // ★ 大小号房两两绑定：合并成一张卡片显示（用户要求视觉上包在一起）
            var rendered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in list)
            {
                if (rendered.Contains(r.Id)) continue;

                if (r.Kind == RoomKind.PrivatePair && r.PairId.Length > 0)
                {
                    var big = r.PairRole == "big" ? r
                            : list.FirstOrDefault(x => x.PairId == r.PairId && x.PairRole == "big");
                    var small = r.PairRole == "small" ? r
                            : list.FirstOrDefault(x => x.PairId == r.PairId && x.PairRole == "small");

                    if (big != null) rendered.Add(big.Id);
                    if (small != null) rendered.Add(small.Id);

                    RoomList.Children.Add(RoomCard(big ?? small ?? r, small, big));
                }
                else
                {
                    rendered.Add(r.Id);
                    RoomList.Children.Add(RoomCard(r));
                }
            }
        
            SubText.Text = RoomList.Children.Count.ToString();
            // 列表重建完，右侧详情同样基于新数据重渲染
            RefreshDetailFromList();
        }

        private static TextBlock LabelText(string value, string color = "TextSecondary", double size = 12, bool strong = false)
        {
            var text = new TextBlock
            {
                Text = value, FontSize = size, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, color);
            return text;
        }

        private static Border Tile(UIElement content, string background, Thickness padding)
        {
            var border = new Border { Child = content, BorderThickness = new(1), Padding = padding };
            border.SetResourceReference(Border.BackgroundProperty, background);
            border.SetResourceReference(Border.BorderBrushProperty, "DesktopGlassEdge");
            border.SetResourceReference(Border.CornerRadiusProperty, "DesktopCardRadius");
            return border;
        }

        private Border Symbol(string value, bool glyph, bool highlighted = false)
        {
            UIElement icon;
            if (glyph)
            {
                var path = new System.Windows.Shapes.Path
                {
                    Data = (Geometry)FindResource(value), Stretch = Stretch.Uniform, Width = 17,
                    Height = 17, StrokeThickness = 1.4, VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
                    value == "ChairGlyph" ? "TextSecondary" : "DesktopAccent");
                icon = path;
            }
            else
            {
                var initial = LabelText(value, "DesktopAccent", 14, true);
                initial.HorizontalAlignment = HorizontalAlignment.Center;
                icon = initial;
            }
            var tile = Tile(icon, glyph && !highlighted ? "DesktopSelection" : "DesktopPanel", new());
            tile.Height = tile.Width = 35;
            tile.Margin = new(0, 0, 11, 0);
            tile.CornerRadius = new(glyph ? 14 : 18);
            return tile;
        }

        private static System.Windows.Shapes.Rectangle Stitch(double inset)
        {
            var stitch = new System.Windows.Shapes.Rectangle
            {
                StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 2 },
                RadiusX = 12, RadiusY = 12, Margin = new(inset), IsHitTestVisible = false
            };
            stitch.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "DesktopGlassEdge");
            return stitch;
        }

        private static string PairTitle(LobbyRoom any) => any.Title.Replace("（大号）", "").Replace("（小号）", "");
        private static bool Joined(LobbyRoom? room) => room?.Seats.Any(s =>
            string.Equals(s.UserId, DeviceIdentity.Code, StringComparison.OrdinalIgnoreCase)) == true;
        private static string CountLabel(LobbyRoom? room) => room == null ? "未创建" : $"{room.OnlineCount}/{room.RequiredCount}";

        private Button RoomCard(LobbyRoom room, LobbyRoom? small = null, LobbyRoom? big = null)
        {
            bool pair = big != null || small != null;
            bool selected = _selected?.Id == room.Id || (small != null && _selected?.Id == small.Id);
            var line = new DockPanel();
            line.Children.Add(Symbol(pair ? "CoopGlyph" : "PeopleGlyph", true, selected));
            var count = LabelText(Joined(room) || Joined(small) ? "已加入" :
                pair ? $"大 {CountLabel(big)} · 小 {CountLabel(small)}" : CountLabel(room),
                selected ? "DesktopAccent" : "TextSecondary");
            count.Margin = new(7, 0, 0, 0);
            DockPanel.SetDock(count, Dock.Right);
            line.Children.Add(count);
            var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            copy.Children.Add(LabelText(pair ? PairTitle(room) : room.Title, selected ? "DesktopAccent" : "TextPrimary", 14, true));
            var caption = LabelText($"{room.KindText} · {room.OwnerName}");
            caption.Margin = new(0, 4, 0, 0);
            copy.Children.Add(caption);
            line.Children.Add(copy);
            var button = new Button
            {
                Content = line, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new(10, 9, 10, 9), Margin = new(0, 3, 0, 3), MinHeight = 62,
                Tag = "glass-rollup", Background = Brushes.Transparent, BorderThickness = new(0)
            };
            button.SetResourceReference(StyleProperty, "DesktopButton");
            if (selected)
            {
                button.SetResourceReference(BackgroundProperty, "DesktopSelection");
                button.SetResourceReference(BorderBrushProperty, "DesktopGlassEdge");
                button.BorderThickness = new(1);
                var frame = new Grid { Margin = new(-10, -9, -10, -9) };
                button.Content = frame;
                line.Margin = new(10, 9, 10, 9);
                frame.Children.Add(line);
                frame.Children.Add(Stitch(3));
            }
            System.Windows.Automation.AutomationProperties.SetName(button, $"{room.Title} · {count.Text}");
            button.Click += async (_, _) => await SelectRoomAsync(room);
            return button;
        }

        private async Task SelectRoomAsync(LobbyRoom r)
        {
            _selected = r;
            if (r.Kind == RoomKind.PrivatePair && TabFour.IsChecked == true ||
                r.Kind == RoomKind.PrivateFour && TabTwo.IsChecked == true)
            {
                TabAll.IsChecked = true;
                TabFour.IsChecked = TabTwo.IsChecked = false;
            }
            RenderDetail(r);
            await ReloadAsync(_pageActivity?.Token ?? default).ConfigureAwait(true);
        }

        private void ResetDetail()
        {
            _selected = null;
            DetailPanel.Children.Clear();
            DetailPanel.Children.Add(EmptyArt("girl3", 164));
            var notice = LabelText("选择房间查看详情。", "TextSecondary", 14);
            notice.SetResourceReference(FrameworkElement.HorizontalAlignmentProperty, "MoonNoticeAlignment");
            DetailPanel.Children.Add(notice);
            DetailStatus.Text = "";
            ActionPanel.Visibility = Visibility.Collapsed;
        }

        private void RenderDetail(LobbyRoom r)
        {
            DetailPanel.Children.Clear();
            bool pair = r.Kind == RoomKind.PrivatePair && r.PairId.Length > 0;
            LobbyRoom? Side(string side) => _rooms.FirstOrDefault(x => x.PairId == r.PairId && x.PairRole == side);
            var big = pair ? Side("big") : null;
            var small = pair ? Side("small") : null;
            var owner = big ?? small ?? r;
            bool mine = string.Equals(owner.OwnerId, DeviceIdentity.Code, StringComparison.OrdinalIgnoreCase);
            bool joined = Joined(r) || Joined(big) || Joined(small);
            bool ready = pair ? big != null && small != null && big.OnlineCount >= big.RequiredCount &&
                small.OnlineCount >= small.RequiredCount : r.CanDepart;
            DetailStatus.Text = joined ? "已加入" : r.Departed ? "已发车" : ready ? "可发车" : "等待加入";

            var banner = new DockPanel();
            var art = new Image { Height = 80, MaxWidth = 153, Margin = new(8, 0, 0, 0) };
            art.SetResourceReference(StyleProperty, "ThemeCornerImage");
            art.SetResourceReference(Image.SourceProperty, "V8Corner");
            DockPanel.SetDock(art, Dock.Right);
            banner.Children.Add(art);
            var summary = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            summary.Children.Add(LabelText(pair ? PairTitle(r) : r.Title, "TextPrimary", 19, true));
            var subtitle = LabelText($"♔  房主　{owner.OwnerName} · {r.KindText}" +
                (r.Code.Length > 0 ? $"　房间码 {r.Code}" : ""));
            subtitle.Margin = new(0, 6, 0, 0);
            summary.Children.Add(subtitle);
            banner.Children.Add(summary);
            var summaryFrame = new Grid { MinHeight = 88 };
            var backdrop = Tile(new Grid(), "DesktopSelection", new());
            var pattern = Tile(banner, "V8HeaderBrush", new(18, 3, 12, 3));
            summaryFrame.Children.Add(backdrop);
            summaryFrame.Children.Add(pattern);
            summaryFrame.Children.Add(Stitch(4));
            DetailPanel.Children.Add(summaryFrame);

            var roster = new WrapPanel { Margin = new(0, 14, 0, 1), MinHeight = 33 };
            var total = LabelText($"房间成员　{CountLabel(r)}", "TextPrimary", 14, true);
            total.Margin = new(0, 0, 16, 0);
            total.MinHeight = 33;
            roster.Children.Add(total);
            if (pair)
            {
                void AddSide(string name, LobbyRoom? side)
                {
                    var button = new Button { Content = $"{name} {CountLabel(side)}", IsEnabled = side != null,
                        Margin = new(0, 2, 6, 2), Padding = new(9, 5, 9, 5), FontSize = 12 };
                    button.SetResourceReference(StyleProperty, side?.Id == r.Id ? "PrimaryButton" : "GhostButton");
                    if (side != null) button.Click += async (_, _) => await SelectRoomAsync(side);
                    roster.Children.Add(button);
                }
                AddSide("大号房", big);
                AddSide("小号房", small);
            }
            DetailPanel.Children.Add(roster);
            var seats = new UniformGrid { Columns = 2, Margin = new(-5, 0, -5, -5) };
            var online = r.Seats.Where(s => s.State == SeatState.Online).ToArray();
            for (int i = 0; i < Math.Max(r.RequiredCount, online.Length); i++)
            {
                var seat = online.ElementAtOrDefault(i);
                var label = seat == null ? "空位" : string.IsNullOrWhiteSpace(seat.DisplayName) ? "在线成员" : seat.DisplayName;
                var role = seat == null ? "等待加入" :
                    string.Equals(seat.UserId, r.OwnerId, StringComparison.OrdinalIgnoreCase) ? "房主" :
                    string.Equals(seat.UserId, DeviceIdentity.Code, StringComparison.OrdinalIgnoreCase) ? "我" : "队员";
                var line = new DockPanel();
                line.Children.Add(Symbol(seat == null ? "ChairGlyph" : System.Globalization.StringInfo.GetNextTextElement(label), seat == null, true));
                var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                copy.Children.Add(LabelText(label, seat == null ? "TextSecondary" : "TextPrimary", 14, seat != null));
                var roleLabel = LabelText(role);
                roleLabel.Margin = new(0, 3, 0, 0);
                copy.Children.Add(roleLabel);
                line.Children.Add(copy);
                var slot = Tile(line, seat == null ? "DesktopPanel" : "DesktopRow", new(13, 10, 13, 10));
                slot.Margin = new(5);
                slot.MinHeight = 64;
                if (seat == null)
                {
                    slot.BorderThickness = new();
                    var vacant = new Grid { Children = { slot, Stitch(5) } };
                    seats.Children.Add(vacant);
                }
                else seats.Children.Add(slot);
            }
            DetailPanel.Children.Add(seats);
            total.ToolTip = pair ? "大小号两间均达到人数要求后，由房主发车。" : $"满 {r.RequiredCount} 人后，由房主发车。";
            ActionPanel.Visibility = Visibility.Visible;
            BtnJoin.Visibility = joined ? Visibility.Collapsed : Visibility.Visible;
            BtnDepart.Visibility = mine && ready ? Visibility.Visible : Visibility.Collapsed;
            BtnEditCode.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
            BtnLeave.Visibility = joined ? Visibility.Visible : Visibility.Collapsed;
            BtnDelete.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void Tab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton me) return;
            TabAll.IsChecked = me == TabAll;
            TabFour.IsChecked = me == TabFour;
            TabTwo.IsChecked = me == TabTwo;
            ResetDetail();
            await ReloadAsync();
        }

        /// <summary>我的发车动作：设置本用户在房间发车时要执行什么。</summary>
        private async void MyDepart_Click(object sender, RoutedEventArgs e)
        {
            // 配置在窗口内点「保存当前账号」时就已经写入，关闭窗口只是退出。
            var dlg = new MyDepartWindow(SelectedSession) { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
            await ReloadAsync();
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            // ReloadAsync 内部会重建列表 + 重渲染详情
            await ReloadAsync().ConfigureAwait(true);
        }

        /// <summary>
        /// 用最新的 _rooms 重建右侧详情。
        /// 房间被删了就清空详情。
        /// </summary>
        private void RefreshDetailFromList()
        {
            var fresh = _rooms.FirstOrDefault(x => x.Id == _selected?.Id);
            if (fresh == null) ResetDetail();
            else RenderDetail(_selected = fresh);
        }

        /// <summary>新建房间：选模式 → 填名称 → 填房间码。</summary>
        private async void CreateRoom_Click(object sender, RoutedEventArgs e)
        {
            var pick = new LobbyRoomKindWindow { Owner = Window.GetWindow(this) };
            if (pick.ShowDialog() != true) return;

            if (pick.SelectedKind == RoomKind.PrivatePair)
                await CreatePairRoomFlowAsync();
            else
                await CreateFourRoomFlowAsync();
        }

        private async Task CreateFourRoomFlowAsync()
        {
            var exist = _rooms.FirstOrDefault(r =>
                r.OwnerId == _me.UserName && r.Kind == RoomKind.PrivateFour);
            if (exist != null)
            {
                ThemedMessage.Info(Window.GetWindow(this), "提示", "你已经有一个私人房间了：「" + exist.Title + "」。\n\n"
                    + "每种模式各能建一个，可以先关掉原来的再建。");
                await SelectRoomAsync(exist);
                return;
            }

            var nameDlg = new InputDialogWindow("房间名称", "给自己房间起个名字", _me.DisplayName + " 的房间");
            if (Window.GetWindow(this) is Window o1) nameDlg.Owner = o1;
            if (nameDlg.ShowDialog() != true) return;
            string title = (nameDlg.ResultText ?? "").Trim();
            if (title.Length == 0) { ThemedMessage.Info(Window.GetWindow(this), "提示", "房间名称不能为空。"); return; }

            // ★ 发车人数 2-4 可配
            var sizeDlg = new LobbyDepartSizeWindow("发车人数",
                "这个房间满多少人自动发车（2-4 人可选）。", 4);
            if (Window.GetWindow(this) is Window os) sizeDlg.Owner = os;
            if (sizeDlg.ShowDialog() != true) return;
            int departSize = sizeDlg.SelectedSize;

            while (true)
            {
                // ★ 房主自己设置房间码（用户要求：自己设更安全，相当于只有自己知道的通行证）。
                var codeDlg = new InputDialogWindow("房间码",
                    "自己设一个只有你知道的码，发给队友才能进来。任意字符都行。", "");
                if (Window.GetWindow(this) is Window o2) codeDlg.Owner = o2;
                if (codeDlg.ShowDialog() != true) return;

                string code = (codeDlg.ResultText ?? "").Trim();
                if (code.Length == 0) { ThemedMessage.Info(Window.GetWindow(this), "提示", "房间码不能为空。"); continue; }

                var res = await LobbyApi.CreateFourAsync(title, code, departSize).ConfigureAwait(true);
                if (!res.Ok) { ThemedMessage.Info(Window.GetWindow(this), "提示", res.Message); return; }

                await ReloadAsync();
                var created = _rooms.FirstOrDefault(x => x.Id == res.Room?.Id);
                if (created != null) await SelectRoomAsync(created);

                ThemedMessage.Info(Window.GetWindow(this), "提示", "房间已创建。\n\n名称：" + title + "\n房间码：" + code
                    + "\n发车人数：" + departSize + " 人"
                    + "\n\n★ 房间码只你自己能看到，把它发给队友，他们点「加入房间」填码进来。");
                return;
            }
        }

        private async Task CreatePairRoomFlowAsync()
        {
            var exist = _rooms.FirstOrDefault(r =>
                r.OwnerId == _me.UserName && r.Kind == RoomKind.PrivatePair);
            if (exist != null)
            {
                ThemedMessage.Info(Window.GetWindow(this), "提示", "你已经有一对私人·大小号房了：「" + exist.Title + "」。\n\n"
                    + "每种模式各能建一个，可以先关掉原来的再建。");
                await SelectRoomAsync(exist);
                return;
            }

            var nameDlg = new InputDialogWindow("房间名称", "这一对房间共用同一个名字", _me.DisplayName + " 的大小号房");
            if (Window.GetWindow(this) is Window o1) nameDlg.Owner = o1;
            if (nameDlg.ShowDialog() != true) return;
            string title = (nameDlg.ResultText ?? "").Trim();
            if (title.Length == 0) { ThemedMessage.Info(Window.GetWindow(this), "提示", "房间名称不能为空。"); return; }

            // ★ 大号房发车人数（2-4）
            var bigSizeDlg = new LobbyDepartSizeWindow("大号房发车人数",
                "大号房满多少人发车（2-4 人可选）。", 2);
            if (Window.GetWindow(this) is Window ob) bigSizeDlg.Owner = ob;
            if (bigSizeDlg.ShowDialog() != true) return;
            int bigSize = bigSizeDlg.SelectedSize;

            // ★ 小号房发车人数（2-4）
            var smallSizeDlg = new LobbyDepartSizeWindow("小号房发车人数",
                "小号房满多少人发车（2-4 人可选）。", 2);
            if (Window.GetWindow(this) is Window os2) smallSizeDlg.Owner = os2;
            if (smallSizeDlg.ShowDialog() != true) return;
            int smallSize = smallSizeDlg.SelectedSize;

            var bigDlg = new InputDialogWindow("大号房房间码", "给大号房设一个码", "");
            if (Window.GetWindow(this) is Window o2) bigDlg.Owner = o2;
            if (bigDlg.ShowDialog() != true) return;
            string bigCode = (bigDlg.ResultText ?? "").Trim();
            if (bigCode.Length == 0) { ThemedMessage.Info(Window.GetWindow(this), "提示", "大号房房间码不能为空。"); return; }

            while (true)
            {
                var smallDlg = new InputDialogWindow("小号房房间码", "给小号房设一个码（不能和大号房相同）", "");
                if (Window.GetWindow(this) is Window o3) smallDlg.Owner = o3;
                if (smallDlg.ShowDialog() != true) return;

                string smallCode = (smallDlg.ResultText ?? "").Trim();
                if (smallCode.Length == 0) { ThemedMessage.Info(Window.GetWindow(this), "提示", "小号房房间码不能为空。"); continue; }
                if (string.Equals(smallCode, bigCode, StringComparison.OrdinalIgnoreCase))
                { ThemedMessage.Info(Window.GetWindow(this), "提示", "大号房和小号房不能用同一个码。"); continue; }

                var res = await LobbyApi.CreatePairAsync(title, bigCode, smallCode, bigSize, smallSize).ConfigureAwait(true);
                if (!res.Ok) { ThemedMessage.Info(Window.GetWindow(this), "提示", res.Message); return; }

                await ReloadAsync();
                var created = _rooms.FirstOrDefault(x => x.Id == res.Big?.Id);
                if (created != null) await SelectRoomAsync(created);

                ThemedMessage.Info(Window.GetWindow(this), "提示", "成对房间已创建。\n\n" + title + "\n"
                    + "大号房码：" + bigCode + "（满 " + bigSize + " 个大号）\n"
                    + "小号房码：" + smallCode + "（满 " + smallSize + " 个小号）\n\n"
                    + "两边都满各自人数才能发车。这两个码只有你能看到。");
                return;
            }
        }

        /// <summary>加入房间：输入房间码 + 指定用哪个用户上线。</summary>
        private async void Join_Click(object sender, RoutedEventArgs e) => await JoinRoomAsync(true);
        private async void JoinByCode_Click(object sender, RoutedEventArgs e) => await JoinRoomAsync(false);

        private async Task JoinRoomAsync(bool useSelection)
        {
            string code;
            string displayName;
            string roleName = "";

            // ★ 始终让用户选账号（自己的房间也一样，因为一台机器可能有 A1/A2/A3）。
            //   区别只在于：自己的房间→房间码预填并锁定；大小号房→可选进哪一间。
            bool isMyRoom = useSelection && _selected != null
                && string.Equals(_selected.OwnerId, DeviceIdentity.Code, StringComparison.OrdinalIgnoreCase);

            string lockCode = "";
            List<(string title, string code)>? offerRooms = null;

            if (isMyRoom && _selected != null)
            {
                // 大小号房：列出两间让用户选
                if (_selected.Kind == RoomKind.PrivatePair && _selected.PairId.Length > 0)
                {
                    offerRooms = _rooms
                        .Where(x => x.PairId == _selected.PairId)
                        .Select(x => (x.Title, x.Code))
                        .ToList();
                }
                else
                {
                    lockCode = _selected.Code;
                }
            }

            var dlg = new JoinRoomWindow(SelectedSession, lockCode, offerRooms)
            {
                Owner = Window.GetWindow(this)
            };
            if (dlg.ShowDialog() != true) return;

            code = dlg.RoomCode;
            displayName = dlg.DisplayName;
            roleName = dlg.RoleName;

            var res = await LobbyApi.JoinAsync(code, displayName, roleName)
                                    .ConfigureAwait(true);

            if (!res.Ok)
            {
                ThemedMessage.Info(Window.GetWindow(this), "提示", res.Message);
                return;
            }

            await ReloadAsync();
            var room = _rooms.FirstOrDefault(r =>
                string.Equals(r.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
            if (room != null) await SelectRoomAsync(room);
        }

        private async void Leave_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var r = _selected;

            var res = await LobbyApi.LeaveAsync(r.Id).ConfigureAwait(true);

            // ★ 离开后强制重新拉数据，并且**保持选中**（让用户看到自己已下线）
            await ReloadAsync().ConfigureAwait(true);

            var again = _rooms.FirstOrDefault(x => x.Id == r.Id);
            if (again != null)
            {
                _selected = again;
                RenderDetail(again);
            }
            else
            {
                ResetDetail();
            }
        }

        private async void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var r = _selected;

            string extra = r.Kind == RoomKind.PrivatePair ? "\n\n（配对的大小号房也会一起关闭）" : "";
            if (!ThemedMessage.Confirm(Window.GetWindow(this), "确认", "关闭房间「" + r.Title + "」？" + extra)) return;

            var del = await LobbyApi.DeleteAsync(r.Id).ConfigureAwait(true);
            if (!del.Ok)
            {
                ThemedMessage.Info(Window.GetWindow(this), "提示", del.Message);
                return;
            }

            ResetDetail();
            await ReloadAsync();
        }

        private async void EditCode_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var r = _selected;

            var dlg = new InputDialogWindow("修改房间码", "新房间码（任意字符）", r.Code);
            if (Window.GetWindow(this) is Window o) dlg.Owner = o;
            if (dlg.ShowDialog() != true) return;

            string code = (dlg.ResultText ?? "").Trim();
            if (code.Length == 0) { ThemedMessage.Info(Window.GetWindow(this), "提示", "房间码不能为空。"); return; }

            var chg = await LobbyApi.ChangeCodeAsync(r.Id, code).ConfigureAwait(true);
            if (!chg.Ok) { ThemedMessage.Info(Window.GetWindow(this), "提示", chg.Message); return; }

            await ReloadAsync();
            var again = _rooms.FirstOrDefault(x => x.Id == r.Id);
            if (again != null) RenderDetail(again);
        }

        /// <summary>
        /// 执行本用户的发车动作。
        /// 独立于大厅界面运行，失败只记日志不打断界面。
        /// </summary>
        /// <summary>
        /// 为**指定账号**执行它的发车动作。
        /// BGI 路径严格按该账号查（不会错用别人的）。
        /// </summary>
        private async Task RunDepartForUserAsync(string displayName, LobbyApi.DepartConfig d)
        {
            string user = displayName;
            try
            {
                // 房间里的显示名可以是账号备注。通过唯一匹配拿到本机的 Windows 用户名。
                var accountMatches = App.Config.Accounts.Where(a =>
                        string.Equals(a.UserName, displayName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.DisplayName, displayName, StringComparison.OrdinalIgnoreCase))
                    .Select(a => a.UserName).Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                if (accountMatches.Length > 1)
                {
                    LogBus.Warn("发车动作失败：显示名「" + displayName + "」对应多个本机账号");
                    return;
                }
                if (accountMatches.Length == 1) user = accountMatches[0];

                switch (d.Mode)
                {
                    case "action":
                    {
                        var act = App.Config.Actions.FirstOrDefault(a => a.Id == d.ActionId);
                        if (act == null)
                        {
                            LogBus.Warn("发车动作失败：" + user + " 的快捷动作不存在");
                            return;
                        }
                        var r = await ActionService.ExecuteAsync(act, App.Config);
                        string succeeded = act.BgiQueueMode == BgiQueueMode.Off ? "已执行" : "已提交";
                        LogBus.Write(r.Ok ? LogLevel.Ok : LogLevel.Error,
                            "发车动作「" + user + " · " + act.Name + "」" + (r.Ok ? succeeded : "失败"),
                            r.Message);
                        break;
                    }

                    case "dragon":
                    case "groups":
                    {
                        var queueMode = App.Config.Settings.GetDepartBgiQueueMode(user);
                        // ★ 严格按这个账号查 BGI 路径
                        // ★ 统一走解析器：手动指定 > 正在运行 > 记忆
                        string exe = BgiPathResolver.GetPath(user);

                        if (exe.Length == 0 || !System.IO.File.Exists(exe))
                        {
                            LogBus.Warn("发车动作失败：" + user + " 没有可用的 BGI 路径");
                            return;
                        }

                        string args = d.Mode == "dragon"
                            ? "--startOneDragon \"" + d.DragonName + "\""
                            : "--startGroups " + d.Groups;

                        // 找该账号的会话
                        var sessions = await SessionService.QueryAsync();
                        var s = SessionService.Find(sessions, user);
                        if (s == null)
                        {
                            LogBus.Warn("发车动作失败：" + user + " 没有会话（未上线）");
                            return;
                        }

                        if (queueMode != BgiQueueMode.Off)
                        {
                            string? dragon = d.Mode == "dragon" ? d.DragonName?.Trim() : null;
                            string[] groups = [];
                            if (d.Mode == "dragon" ? string.IsNullOrWhiteSpace(dragon)
                                : !BgiTaskArguments.TryParseGroups(d.Groups ?? "", out groups))
                            {
                                LogBus.Warn("发车动作失败：" + user + " 没有有效的一条龙方案或配置组");
                                return;
                            }

                            var result = await ActionService.SubmitBgiTasksAsync(s.Id, exe, dragon, groups);
                            LogBus.Write(result.Ok ? LogLevel.Ok : LogLevel.Error,
                                "发车动作 BGI「" + user + "」" + (result.Ok ? "已提交" : "提交失败"),
                                result.Message);
                            break;
                        }

                        // ★ 停 BGI 是**必须**的：一条龙 / 配置组都要求 BGI 空闲，
                        //   不先停会冲突。停止方式读该账号 BGI 的 cancelTaskHotkey。
                        //   关闭原神是可选项，读本地配置（不经过服务器）。
                        //   全部按 SessionId 过滤，只影响这个账号的进程。
                        bool closeGenshin = false;
                        try
                        {
                            App.Config.Settings.DepartCloseGenshin?
                               .TryGetValue(user, out closeGenshin);
                        }
                        catch { }

                        string? owner = RdpSessionOperation.ResolveOwner(user);
                        if (owner == null || !BgiTaskArguments.StartsTask(args))
                        {
                            LogBus.Warn("发车已阻止：" + user, "无法核实目标用户或任务参数。");
                            return;
                        }

                        bool Authorized() => App.Config.Accounts.Any(a =>
                            string.Equals(a.UserName, user, StringComparison.OrdinalIgnoreCase) &&
                            AccountScope.IsAllowed(a) && (a.SessionId == 0 || a.SessionId == s.Id) &&
                            RdpSessionOperation.UsesLocalSession(a.RdpHost, AccountScope.IsLanAgentPaired(a)));
                        var rr = await SystemLauncher.LaunchRoleBgiAsync(s.Id, owner, exe, args,
                            System.IO.Path.GetDirectoryName(exe)!, closeGenshin, 0, Authorized, default);
                        LogBus.Write(rr.Ok ? LogLevel.Ok : LogLevel.Error,
                            "发车动作 BGI「" + user + "」" + (rr.Ok ? "已启动" : "启动失败"),
                            args + " · " + rr.Message);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                LogBus.Error("发车动作异常（" + user + "）", ex.Message);
            }
        }

        /// <summary>发车。</summary>
        private async void Depart_Click(object sender, RoutedEventArgs e)
        {
            if (_selected == null) return;
            var r = _selected;

            var depRes = await LobbyApi.DepartAsync(r.Id).ConfigureAwait(true);
            bool ok = depRes.Ok;
            string msg = depRes.Message;
            var members = depRes.Targets.Select(t => t.DisplayName).ToList();
            if (!ok)
            {
                ThemedMessage.Info(Window.GetWindow(this), "提示", msg);
                return;
            }

            // ★ 发车后执行发车动作。
            //   服务端下发所有成员（DeviceCode + 各自的动作配置），
            //   本机只执行**自己设备码**那一条。
            string execNote = "";
            try
            {
                var lines = new List<string>();
                string myDevice = DeviceIdentity.Code;

                foreach (var t in depRes.Targets)
                {
                    if (string.IsNullOrEmpty(t.Config.Mode)) continue;

                    // 只执行本机的
                    if (!string.Equals(t.DeviceCode, myDevice, StringComparison.OrdinalIgnoreCase))
                        continue;

                    lines.Add((t.DisplayName.Length > 0 ? t.DisplayName : t.DeviceCode)
                              + " → " + t.Config.Summary);
                    _ = RunDepartForUserAsync(t.DisplayName, t.Config);
                }

                if (lines.Count > 0)
                    execNote = "\n\n本机开始执行：\n" + string.Join("\n", lines);
                else
                    execNote = "\n\n（本机还没设置发车动作，这次不执行。"
                             + "\n点顶部「发车动作」设置。其他成员的客户端会各跑各的。）";
            }
            catch { }

            ThemedMessage.Info(Window.GetWindow(this), "已发车",
                "向 " + members.Count + " 位成员下发开跑通知：\n"
                + string.Join("、", members)
                + execNote + "\n\n发车后成员会自动下线。");

            await ReloadAsync();
            var after = _rooms.FirstOrDefault(x => x.Id == r.Id);
            if (after != null) RenderDetail(after);
        }
    }
}
