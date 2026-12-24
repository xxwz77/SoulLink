using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Theme;
using EngState = SoulLink.Services.EngineState;

namespace SoulLink.Views
{
    public partial class SettingsPage : UserControl
    {
        internal event Action<AgentDeliveryMode, AgentDeliveryStatus>? DeliveryStatusChanged;

        private readonly ObservableCollection<AccountVm> _accounts = new ObservableCollection<AccountVm>();
        private readonly List<RadioButton> _desktopThemeChoices = new();
        private bool _loading;
        private bool _draggingCardTransparency;
        private bool _cardTransparencyChanged;
        private bool _draggingGlassFrost;
        private bool _glassFrostChanged;

        public SettingsPage()
        {
            InitializeComponent();
            foreach (RadioButton tab in SettingsTabs.Children)
                tab.Checked += SettingsSection_Checked;
            CardTransparencySlider.AddHandler(Thumb.DragStartedEvent,
                new DragStartedEventHandler((_, _) => _draggingCardTransparency = true));
            CardTransparencySlider.AddHandler(Thumb.DragCompletedEvent,
                new DragCompletedEventHandler((_, _) =>
                {
                    _draggingCardTransparency = false;
                    SaveCardTransparency();
                }));
            GlassFrostSlider.AddHandler(Thumb.DragStartedEvent,
                new DragStartedEventHandler((_, _) => _draggingGlassFrost = true));
            GlassFrostSlider.AddHandler(Thumb.DragCompletedEvent,
                new DragCompletedEventHandler((_, _) =>
                {
                    _draggingGlassFrost = false;
                    SaveGlassFrost();
                }));
            AddThemeChoices(ThemeEditions, DesktopPalette.Editions);
            var illustrated = DesktopPalette.Featured;
            foreach (var palette in illustrated.Where(choice => !choice.Dark))
                ThemeFeaturedHeaders.Children.Add(new TextBlock
                {
                    Text = palette.StyleName, FontSize = 13, FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(6, 0, 0, 0)
                });
            // 保留同组插画的列顺序，Tab 顺序与画面一致，先浅色行再深色行。
            AddThemeChoices(ThemeFeaturedChoices, illustrated.OrderBy(choice => choice.Dark));
            AddThemeChoices(ThemePlainChoices, DesktopPalette.Light.Concat(DesktopPalette.DarkThemes));
            AddThemeChoices(ThemePortraitChoices, DesktopPalette.Portraits);
            LogList.ItemsSource = LogBus.Entries;
            VersionText.Text = "SoulLink v1.0 · " + (Environment.IsPrivilegedProcess ? "管理员权限" : "普通权限");

            // ★ 网页访问是**全局**功能（不只录像），所以放应用设置
            Loaded += (_, __) =>
            {
                LoadWebSettings();
                LoadRemoteSettings();
                RemoteLink.Changed += RemoteStateChanged;
                WebHost.StatusChanged += WebHostStateChanged;
                ThemeManager.AppearanceChanged += RefreshAppearance;
                RefreshAppearance();
            };
            Unloaded += (_, __) =>
            {
                RemoteLink.Changed -= RemoteStateChanged;
                WebHost.StatusChanged -= WebHostStateChanged;
                OnPageDeactivated();
                ThemeManager.AppearanceChanged -= RefreshAppearance;
                _draggingCardTransparency = false;
                SaveCardTransparency();
                _draggingGlassFrost = false;
                SaveGlassFrost();
            };
        }

        // ══════════ 网页访问 ══════════

        private void WebHostStateChanged()
        {
            if (Dispatcher.CheckAccess()) UpdateWebStatus();
            else Dispatcher.BeginInvoke(UpdateWebStatus);
        }

        private void LoadWebSettings()
        {
            try
            {
                _loading = true;
                int port = App.Config.Settings.WebPort;
                WebPortBox.Text = port > 0 ? port.ToString() : "";
                WebPasswordBox.Text = App.Config.Settings.WebPassword ?? "";
                _loading = false;
                UpdateWebStatus();
            }
            catch (Exception ex) { App.AppendErrorLog("LoadWebSettings", ex); _loading = false; }
        }

        private void WebAccess_Click(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            App.Config.Settings.WebAccessEnabled = WebAccessCheck.IsChecked == true && CanEnableFromForm();
            ApplyWebSettings();
        }

        private bool CanEnableFromForm()
            => int.TryParse(WebPortBox.Text, out int port) && WebAccessPolicy.CanEnable(port, WebPasswordBox.Text);

        private void WebPortBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading || WebPortBox == null || WebPasswordBox == null) return;
            string text = WebPortBox.Text.Trim();
            int port = 0;
            if (text.Length > 0 && (!int.TryParse(text, out port) || !WebAccessPolicy.IsValidPort(port)))
            {
                UpdateWebStatus();
                return;
            }
            var settings = App.Config.Settings;
            settings.WebPort = port;
            if (port == 0) settings.WebAccessEnabled = false;
            ApplyWebSettings();
        }

        private void WebPasswordBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading || WebPortBox == null || WebPasswordBox == null) return;
            string password = WebPasswordBox.Text.Trim();
            var settings = App.Config.Settings;
            if (settings.WebPassword == password) return;
            settings.WebPassword = password;
            settings.WebAuthToken = Guid.NewGuid().ToString("N");
            if (password.Length == 0) settings.WebAccessEnabled = false;
            ApplyWebSettings();
        }

        private void ApplyWebSettings()
        {
            try
            {
                ConfigStore.Save(App.Config);
                WebHost.Apply(App.Config.Settings);
                RelayClient.PushWebSettingsToConnectedAgents();
                UpdateWebStatus();
            }
            catch (Exception ex) { App.AppendErrorLog("ApplyWebSettings", ex); }
        }

        private void WebOpen_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                int port = WebHost.BrowserPort;
                if (port <= 0) return;
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo("http://127.0.0.1:" + port + "/")
                    { UseShellExecute = true });
            }
            catch (Exception ex) { App.AppendErrorLog("WebOpen_Click", ex); }
        }

        private void UpdateWebStatus()
        {
            if (WebStatus == null || WebAccessCheck == null || WebOpenButton == null
                || WebPortBox == null || WebPasswordBox == null) return;
            var settings = App.Config.Settings;
            bool enabled = settings.IsWebAccessEnabled;
            WebAccessCheck.IsChecked = enabled;
            WebAccessCheck.IsEnabled = enabled || CanEnableFromForm();
            WebOpenButton.IsEnabled = WebHost.BrowserPort > 0;
            string portText = WebPortBox.Text.Trim();
            if (portText.Length > 0 && (!int.TryParse(portText, out int port) || !WebAccessPolicy.IsValidPort(port)))
                WebStatus.Text = "请输入 1024 至 65535 之间的端口号。";
            else if (!enabled)
                WebStatus.Text = "网页访问已关闭。";
            else if (WebHost.ServiceRunning)
                WebStatus.Text = "局域网地址 " + WebServer.LanUrl(settings.WebPort);
            else if (WebHost.InternalPort > 0)
                WebStatus.Text = (WebHost.ServiceStarting ? "网页入口正在启动。" : "")
                    + "本机地址 http://127.0.0.1:" + WebHost.InternalPort + "/";
            else
                WebStatus.Text = "网页访问已开启，端口未能监听。请检查端口占用。";
        }

        /// <summary>输入框为空时显示占位文字。</summary>
        private void UpdateLobbyPlaceholder()
        {
            try
            {
                if (LobbyServerPlaceholder == null) return;
                LobbyServerPlaceholder.Visibility =
                    string.IsNullOrWhiteSpace(LobbyServerBox.Text)
                        ? Visibility.Visible : Visibility.Collapsed;
            }
            catch { }
        }

        private void LobbyServerBox_TextChanged(object sender, TextChangedEventArgs e)
            => UpdateLobbyPlaceholder();

        /// <summary>测试联机大厅服务器是否可达。</summary>
        private async void LobbyServerTest_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string url = (LobbyServerBox.Text ?? "").Trim();
                if (url.Length == 0) { LobbyServerStatus.Text = "地址不能为空"; return; }
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    url = "http://" + url;

                LobbyServerStatus.Text = "测试中…";

                string old = Services.LobbyApi.BaseUrl;
                Services.LobbyApi.BaseUrl = url;
                var (ok, msg) = await Services.LobbyApi.PingAsync().ConfigureAwait(true);
                if (!ok) Services.LobbyApi.BaseUrl = old;

                LobbyServerStatus.Text = ok ? ("✓ " + msg) : ("✕ " + msg);
                LobbyServerStatus.Foreground = ok ? UiBrush.Get("MintBrush")
                       : UiBrush.Get("RoseBrush");
            }
            catch (Exception ex)
            {
                LobbyServerStatus.Text = "✕ " + ex.Message;
            }
        }

        /// <summary>保存联机大厅服务器地址。</summary>
        private void LobbyServerSave_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string url = (LobbyServerBox.Text ?? "").Trim();
                if (url.Length == 0) { LobbyServerStatus.Text = "地址不能为空"; return; }
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    url = "http://" + url;

                Services.LobbyApi.SaveToConfig(url);
                // ★ 回填用户填的值，而不是"生效地址"（后者可能是内置默认值）
                LobbyServerBox.Text = Services.LobbyApi.ConfiguredUrl;
                UpdateLobbyPlaceholder();

                LobbyServerStatus.Text = "✓ 已保存";
                LobbyServerStatus.Foreground = UiBrush.Get("MintBrush");

                LogBus.Ok("SoulLink互联服务器地址已更新");
            }
            catch (Exception ex)
            {
                LobbyServerStatus.Text = "✕ " + ex.Message;
            }
        }

        public void Activate()
        {
            ShowGeneralSettings();
            _loading = true;
            TrayCheck.IsChecked = App.Config.Settings.MinimizeToTray;
            StartInTrayCheck.IsChecked = App.Config.Settings.StartInTray;
            RefreshAppearance();
            RemoteCheck.IsChecked = App.Config.Settings.AllowRemoteInvoke;
            FallbackCheck.IsChecked = App.Config.Settings.AllowCurrentSessionFallback;
            OnlyAutomationCheck.IsChecked = App.Config.Settings.OnlyAutomationAccounts;
            if (!_startupUpdateSaving)
            {
                var startup = App.Config.Settings;
                StartupUpdateCheck.IsChecked = startup.CheckUpdatesBeforeAutoConnect;
                StartupUpdateTimeoutBox.Text = startup.StartupUpdateTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
                StartupRdpSpacingBox.Text = startup.StartupRdpSpacingSeconds.ToString(CultureInfo.InvariantCulture);
            }
            ConfigPathText.Text = ConfigStore.ConfigPath;
            ShowDataDirInfo();

            // SoulLink互联服务器地址
            try
            {
                Services.LobbyApi.LoadFromConfig();
                // ★ 只显示用户配置过的地址；未配置就是空（不会把任何默认地址印出来）。
                LobbyServerBox.Text = Services.LobbyApi.ConfiguredUrl;
                UpdateLobbyPlaceholder();
                LobbyServerStatus.Text = "";
            }
            catch { }
            VersionText.Text = "SoulLink v" + typeof(App).Assembly.GetName().Version?.ToString(3) +
                               " · " + (Environment.IsPrivilegedProcess ? "管理员权限" : "普通权限");
            _loading = false;

            RefreshAccounts();
            RebuildBgiPathList();
            _ = DetectAsync();
            _ = RefreshAutoStartAsync();
        }

        // ── BetterGI 路径（每账号一行） ──────────────────────────────────
        //
        // ★ 2.17.45 语义变更（用户要求）：
        //   只有**已绑定**（BgiPinnedUsers 里存在）的账号才会被读取日志。
        //   未绑定 = 零 IO，界面显示"未绑定"，日志类条件也不会列出该账号。
        //   改这个行为的原因：旧版 Resolve(persist:true) 会自动把探测到的路径
        //   写进 BgiPaths，"用户填没填"根本无法判断（实测 A1/A4 全被污染）。

        private void RebuildBgiPathList()
        {
            if (BgiPathList == null) return;
            BgiPathList.Children.Clear();

            var accounts = PrimaryBgiBinding.Rows(App.Config);
            if (accounts.Count == 0)
            {
                BgiPathList.Children.Add(new TextBlock
                {
                    Text = "尚未配置任何 RDP 账号",
                    Style = (Style)FindResource("Caption")
                });
                if (BgiPathStatus != null) BgiPathStatus.Text = "";
                return;
            }

            int unbound = 0, bound = 0;
            foreach (var a in accounts)
            {
                bool pinned = App.Config.Accounts.Contains(a) && BgiPathResolver.IsPinned(a.UserName);
                if (pinned) bound++; else unbound++;
                BgiPathList.Children.Add(BuildBgiRow(a, pinned));
            }

            if (BgiPathStatus != null)
                BgiPathStatus.Text = "共 " + accounts.Count + " 个账号，"
                    + bound + " 个已绑定（会读取日志） · " + unbound + " 个未绑定（不读取任何文件）"
                    + "。未绑定账号在日志类条件里也不会被列出。";
        }

        private UIElement BuildBgiRow(Account a, bool pinned)
        {
            bool primary = AccountScope.IsPrimaryUser(a);
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 用户名 + 昵称
            var name = new TextBlock
            {
                Text = primary ? $"主会话（{a.UserName}）" : string.IsNullOrWhiteSpace(a.DisplayName) || a.DisplayName == a.UserName
                    ? a.UserName
                    : a.DisplayName + "（" + a.UserName + "）",
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = UiBrush.Get("TextPrimary")
            };
            Grid.SetColumn(name, 0);
            grid.Children.Add(name);

            // 路径框
            string saved = "";
            if (!primary || pinned) App.Config.Settings.BgiPaths.TryGetValue(a.UserName, out saved);
            // ★ 未绑定但配置里还残留旧路径（2.17.44 的 Resolve 自动写入的）：
            //   显示成灰字提示，不要让它看起来"已经生效"。
            var box = new TextBox
            {
                Text = saved ?? "",
                Foreground = pinned ? UiBrush.Get("TextPrimary")
                                    : UiBrush.Get("TextMuted"),
                Height = 30,
                Style = (Style)FindResource("InlineTextBox"),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 11,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                ToolTip = pinned
                    ? "已绑定：会读取该路径下的 BGI 日志"
                    : "未绑定：不会读取任何文件。输入路径后回车即可绑定",
                Tag = a.UserName,
                Margin = new Thickness(8, 0, 0, 0)
            };
            // ★ 输入框现在**真的会提交**：回车或失焦即绑定/解绑。
            //   改造前这个框是死的（没有任何 LostFocus/KeyDown 处理），
            //   用户打了路径也不生效，只能靠"从进程取"按钮——这也是
            //   BgiPinnedUsers 一直为空的原因。
            box.KeyDown += (_, e2) =>
            {
                if (e2.Key != Key.Enter) return;
                CommitBgiPath(a, box.Text);
                e2.Handled = true;
            };
            box.LostFocus += (_, __) =>
            {
                if (box.IsLoaded && box.Text != (saved ?? "")) CommitBgiPath(a, box.Text);
            };
            System.Windows.Automation.AutomationProperties.SetName(box, name.Text + " BetterGI 路径");

            Grid.SetColumn(box, 1);
            grid.Children.Add(box);

            // 状态：只有"已绑定/未绑定"两种，因为**只有绑定的账号才会被读日志**。
            // ★ 原来的"手动/自动/记忆"三态让用户以为自动识别也能读日志，
            //   而实际门禁只看 BgiPinnedUsers（见 BgiPathResolver.GetBoundPath）。
            var state = new TextBlock
            {
                Text = pinned ? "已绑定" : "未绑定",
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Foreground = pinned
                    ? UiBrush.Get("DesktopAccent")
                    : UiBrush.Get("AmberBrush")
            };
            Grid.SetColumn(state, 2);
            grid.Children.Add(state);

            // 按钮：从进程取 / 清除
            var ops = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
            if (primary)
            {
                var browse = new Button
                {
                    Content = "选择文件", Style = (Style)FindResource("GhostButton"),
                    FontSize = 10, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 4, 0)
                };
                browse.Click += (_, _) =>
                {
                    var dialog = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = "选择主会话的 BetterGI.exe", Filter = "BetterGI|BetterGI.exe", CheckFileExists = true
                    };
                    if (dialog.ShowDialog(Window.GetWindow(this)) == true) CommitBgiPath(a, dialog.FileName);
                };
                ops.Children.Add(browse);
            }
            var btnProbe = new Button
            {
                Content = "从进程取",
                FontSize = 10,
                Padding = new Thickness(8, 3, 8, 3),
                Style = (Style)FindResource("GhostButton"),
                Tag = a,
                ToolTip = "读取该账号当前正在运行的 BetterGI 路径"
            };
            btnProbe.Click += BgiProbe_Click;
            ops.Children.Add(btnProbe);

            // ★ 2.17.45：去掉了「自动」按钮。
            //
            //   那个按钮原本是"清除手动指定，恢复自动识别"，但改造后
            //   **不存在"自动识别"这条路径** —— 未绑定就是零 IO、不读日志。
            //   留着它会让用户以为点一下就会自动恢复，实际是变成未绑定。
            //   现在只有两种明确动作：「从进程取」（绑定）和输入框清空（解绑）。
            if (pinned)
            {
                var btnClear = new Button
                {
                    Content = "解绑",
                    FontSize = 10,
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(4, 0, 0, 0),
                    Style = (Style)FindResource("GhostButton"),
                    Tag = (a, a.Id, a.UserName),
                    ToolTip = "解除绑定：不再读取该账号的任何日志"
                };
                btnClear.Click += BgiClear_Click;
                ops.Children.Add(btnClear);
            }

            Grid.SetColumn(ops, 3);
            grid.Children.Add(ops);

            return grid;
        }

        /// <summary>
        /// 提交手动输入的 BGI 路径：空白 = 解绑；有效路径 = 绑定。
        /// </summary>
        private void CommitBgiPath(Account account, string text)
        {
            string user = account.UserName;
            bool primary = AccountScope.IsPrimaryUser(account);
            try
            {
                string v = (text ?? "").Trim().Trim('"');
                PrimaryBgiBinding.ValidateSettingsRow(App.Config, account);
                if (v.Length == 0)
                {
                    if (!BgiPathResolver.IsPinned(user)) return;
                    if (!PrimaryBgiBinding.Clear(account, account.Id, user)) return;
                    RebuildBgiPathList();
                    if (BgiPathStatus != null) BgiPathStatus.Text = user + "：已解绑（不再读取该账号的日志）";
                    return;
                }
                if (!System.IO.File.Exists(v))
                {
                    if (BgiPathStatus != null) BgiPathStatus.Text = user + "：路径不存在 → " + v;
                    return;
                }
                v = BgiInstallation.Resolve(v);
                if (App.Config.Accounts.Contains(account) && BgiPathResolver.IsPinned(user)
                    && string.Equals(BgiPathResolver.GetBoundPath(user), BgiPathResolver.Normalize(v), StringComparison.OrdinalIgnoreCase))
                    return;   // 没变化，避免每次失焦都写盘

                if (primary)
                {
                    PrimaryBgiBinding.Bind(account, v);
                    RefreshAccounts();
                }
                else BgiDataCenter.SetPath(user, v);
                RebuildBgiPathList();
                if (BgiPathStatus != null) BgiPathStatus.Text = user + "：已绑定 → " + v;
            }
            catch (Exception ex)
            {
                if (BgiPathStatus != null) BgiPathStatus.Text = user + "：绑定失败：" + ex.Message;
            }
        }

        /// <summary>从正在运行的进程读取该账号的 BGI 路径并填入。</summary>
        private async void BgiProbe_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not Account account) return;
            string user = account.UserName;
            try
            {
                PrimaryBgiBinding.ValidateSettingsRow(App.Config, account);
                b.IsEnabled = false;
                if (AccountScope.IsPrimaryUser(account))
                {
                    var paths = await Task.Run(() =>
                    {
                        var session = QuickActionPlan.ResolveCurrentPrimarySession();
                        if (session == null || !QuickActionPlan.CanUseCurrentPrimarySession(account, session))
                            throw new InvalidOperationException("无法核实当前主会话。");
                        return BgiLogWatcher.DiscoverAll().Where(p => p.SessionId == session.Id)
                            .Select(p => p.ExePath).Where(p => !string.IsNullOrWhiteSpace(p))
                            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                    });
                    if (!b.IsLoaded) return;
                    if (paths.Length == 1) CommitBgiPath(account, paths[0]);
                    else BgiPathStatus.Text = paths.Length == 0 ? "主会话中没有运行 BetterGI，请选择文件。"
                        : "主会话运行了多个 BetterGI，请手动选择文件。";
                    return;
                }
                var info = await Task.Run(() => BgiPathResolver.Resolve(user, persist: false));
                if (!info.Running || !info.HasPath)
                {
                    if (BgiPathStatus != null)
                        BgiPathStatus.Text = user + "：没有找到正在运行的 BetterGI";
                    return;
                }

                if (b.IsLoaded) CommitBgiPath(account, info.Path);
            }
            catch (Exception ex)
            {
                if (BgiPathStatus != null) BgiPathStatus.Text = "读取失败：" + ex.Message;
            }
            finally { b.IsEnabled = true; }
        }

        /// <summary>解绑：不再读取该账号的任何日志。</summary>
        private void BgiClear_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not (Account account, string id, string user)) return;
            try
            {
                if (!PrimaryBgiBinding.Clear(account, id, user)) return;
                RebuildBgiPathList();
                if (BgiPathStatus != null) BgiPathStatus.Text = user + "：已解绑（不再读取该账号的日志）";
            }
            catch (Exception ex)
            {
                if (BgiPathStatus != null) BgiPathStatus.Text = "操作失败：" + ex.Message;
            }
        }

        private void RefreshAccounts()
        {
            _accounts.Clear();
            foreach (var a in AccountScope.Accounts(App.Config))
                _accounts.Add(new AccountVm(a));
        }

        private bool _deliveryBusy;
        private int _deliveryCheck;
        private Func<Task<(bool ok, string message)>>? _engineAction;

        private async void EngineAction_Click(object sender, RoutedEventArgs e)
        {
            if (_deliveryBusy || _engineAction is not { } action) return;
            string operation = (string)EngineAction.Content;
            bool restoreFocus = EngineAction.IsKeyboardFocused;
            SetDeliveryBusy(true);
            ShowDeliveryResult(operation + "中…", "TextMuted");
            try
            {
                var (ok, message) = await action();
                ShowDeliveryResult(message, ok ? "TextPrimary" : "RoseBrush");
                if (ok) LogBus.Ok(operation, message);
                else LogBus.Warn(operation + "未完成", message);
            }
            catch (Exception error)
            {
                App.AppendErrorLog("AgentDeliveryAction", error);
                ShowDeliveryResult(operation + "失败 · " + error.Message, "RoseBrush");
            }
            finally
            {
                SetDeliveryBusy(false);
                await DetectAsync();
                if (restoreFocus && EngineAction.IsVisible && Window.GetWindow(this)?.IsActive == true &&
                    (Keyboard.FocusedElement == null || Keyboard.FocusedElement == EngineAction))
                    EngineAction.Focus();
            }
        }

        private void SetDeliveryBusy(bool busy)
        {
            _deliveryBusy = busy;
            EngineAction.IsEnabled = !busy;
            EngineRedetect.IsEnabled = !busy;
            DeliveryModeCombo.IsEnabled = !busy;
            BrokerPanel.IsEnabled = !busy;
        }

        private void ShowDeliveryResult(string message, string color = "TextPrimary")
        {
            EngineActionResult.Text = message;
            EngineActionResult.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            EngineActionResult.SetResourceReference(TextBlock.ForegroundProperty, color);
        }

        private async Task DetectAsync()
        {
            if (_deliveryBusy) return;
            int request = ++_deliveryCheck;
            var mode = ApplyDeliveryModeToUi();
            EngineState.Text = "检测中…";
            EnginePath.Text = "";
            EngineVer.Visibility = Visibility.Collapsed;
            EngineAction.Visibility = Visibility.Collapsed;
            EngineRestartAsAdmin.Visibility = Visibility.Collapsed;
            UiBrush.BindColor(EngineDot, GlowDot.ColorProperty, "TextMuted");

            AgentDeliveryStatus status;
            try { status = await Task.Run(() => AgentDeliveryStatus.Inspect(mode)).ConfigureAwait(false); }
            catch (Exception error)
            {
                App.AppendErrorLog("InspectAgentDelivery", error);
                status = new(EngState.Error, "无法检测跨会话投送。请重新检测或查看应用日志。", "");
            }
            if (Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (request == _deliveryCheck && !_deliveryBusy && mode == App.Config.Settings.DeliveryMode)
                    RenderDeliveryStatus(mode, status);
            });
        }

        internal void ApplyBackgroundDeliveryStatus(AgentDeliveryMode mode, AgentDeliveryStatus status)
        {
            if (!IsLoaded || !IsVisible || _deliveryBusy || mode != App.Config.Settings.DeliveryMode) return;
            ++_deliveryCheck;
            RenderDeliveryStatus(mode, status, notify: false);
        }

        private void RenderDeliveryStatus(AgentDeliveryMode mode, AgentDeliveryStatus status, bool notify = true)
        {
            var (color, title) = status.Presentation(mode);
            UiBrush.BindColor(EngineDot, GlowDot.ColorProperty, color);
            EngineState.Text = title;
            EnginePath.Text = status.Detail;
            EngineVer.Text = status.Versions;
            EngineVer.Visibility = status.Versions.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            bool canRestart = mode == AgentDeliveryMode.SystemTask ||
                mode == AgentDeliveryMode.WindowsService && status.State != EngState.NotInstalled;
            EngineRestartAsAdmin.Visibility = canRestart && !SystemLauncher.IsElevated ? Visibility.Visible : Visibility.Collapsed;

            (string? Label, Func<Task<(bool ok, string message)>>? Run) action = (mode, status.State) switch
            {
                (AgentDeliveryMode.WindowsService, EngState.NotInstalled) =>
                    ("安装 Windows 服务", AgentSync.InstallBrokerAsync),
                (AgentDeliveryMode.WindowsService, EngState.NotRunning) =>
                    ("启动 Windows 服务", AgentSync.InstallBrokerAsync),
                (AgentDeliveryMode.WindowsService, var state) when AgentSync.RequiresUpdate(state) =>
                    ("更新引擎组件", () => AgentSync.RepairAsync()),
                (AgentDeliveryMode.WindowsService, EngState.Error) when SystemLauncher.IsElevated =>
                    ("修复 Windows 服务", AgentSync.InstallBrokerAsync),
                (AgentDeliveryMode.SystemTask, var state) when state != EngState.Ready && state != EngState.ChannelDown &&
                    (SystemLauncher.IsElevated || state != EngState.Error) =>
                    ("修复计划任务投送", SystemLauncher.RepairScheduledDeploymentAsync),
                _ => (null, null),
            };
            _engineAction = action.Run;
            EngineAction.Content = action.Label;
            EngineAction.Visibility = action.Label == null ? Visibility.Collapsed : Visibility.Visible;
            if (notify) DeliveryStatusChanged?.Invoke(mode, status);
        }

        private AgentDeliveryMode ApplyDeliveryModeToUi()
        {
            var mode = App.Config.Settings.DeliveryMode;
            DeliveryModeCombo.SelectedIndex = (int)mode;
            BrokerPanel.Visibility = mode == AgentDeliveryMode.WindowsService ? Visibility.Visible : Visibility.Collapsed;
            ManualPanel.Visibility = mode == AgentDeliveryMode.Manual ? Visibility.Visible : Visibility.Collapsed;
            DeliveryModeHint.ToolTip = mode switch
            {
                AgentDeliveryMode.WindowsService => "更新服务和代理后，Windows 服务会在本次登录期间守护本机代理，异常退出时自动恢复。主程序关闭期间暂停远控，重新连接时核验身份。局域网账号仍使用远端配对代理。",
                AgentDeliveryMode.Manual => "请在目标本机 Windows 会话运行 SoulLink.Agent.exe。局域网账号在远端启动已配对的代理。",
                _ => "请保持 SoulLink 以管理员身份运行。主程序会通过 SYSTEM 计划任务投送本机代理，掉线后自动重试。退出主程序后停止守护。局域网账号仍使用远端配对代理。",
            };
            DeliveryModeHint.Text = mode switch
            {
                AgentDeliveryMode.WindowsService => "由常驻服务守护。",
                AgentDeliveryMode.Manual => "不自动投送。需要在目标会话中启动代理。",
                _ => "由主程序守护 SYSTEM 计划任务。"
            };
            return mode;
        }

        private async void DeliveryMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || _deliveryBusy || DeliveryModeCombo is not { SelectedIndex: >= 0 } combo) return;
            var settings = App.Config.Settings;
            var wanted = (AgentDeliveryMode)combo.SelectedIndex;
            if (wanted == settings.DeliveryMode) return;

            SetDeliveryBusy(true);
            ShowDeliveryResult("");
            try
            {
                bool manual = wanted == AgentDeliveryMode.Manual;
                if (!manual) settings.UseBrokerChannel = wanted == AgentDeliveryMode.WindowsService;
                if (manual != settings.ManualAgentMode)
                    ShowDeliveryResult(await Services.ManualAgentMode.SetEnabledAsync(manual));
                else
                {
                    ConfigStore.Save(App.Config);
                    ManualAgentMode.NotifyLocalDeliveryChanged();
                    AgentSync.RequestRecheck("投送方式已切换");
                }
                LogBus.Info("投送方式已切换", ((ListBoxItem)combo.SelectedItem).Content.ToString() ?? "");
            }
            catch (Exception error)
            {
                App.AppendErrorLog("ChangeAgentDeliveryMode", error);
                ShowDeliveryResult("切换投送方式失败 · " + error.Message, "RoseBrush");
            }
            finally
            {
                SetDeliveryBusy(false);
                await DetectAsync();
            }
        }

        private void BrokerManage_Click(object sender, RoutedEventArgs e) => new BrokerWindow { Owner = Window.GetWindow(this) }.Show();

        internal void ShowGeneralSettings(bool scrollToDelivery = false)
        {
            ShowSettingsSection(GeneralTab);
            if (scrollToDelivery) GeneralSettingsScroll.ScrollToTop();
        }

        internal void ShowLanPairing(string accountId)
        {
            ShowSettingsSection(LanTab);
            LanAccount.SelectedItem = (LanAccount.ItemsSource as Account[])?.FirstOrDefault(account => account.Id == accountId);
            ShowLanStatus();
            _ = Dispatcher.InvokeAsync(() =>
            {
                LanPairingCard.BringIntoView();
                LanAccount.Focus();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void SettingsSection_Checked(object sender, RoutedEventArgs e)
        {
            var tab = (RadioButton)sender;
            ApplySettingsSection(tab);
        }

        internal void ShowSettingsSection(RadioButton tab)
        {
            if (tab.IsChecked == true) ApplySettingsSection(tab);
            else tab.IsChecked = true; // Checked 同步更新页面，避免重复加载。
        }

        private void ApplySettingsSection(RadioButton tab)
        {
            FrameworkElement selected = tab == StartupTab ? StartupPanel
                : tab == BindingTab ? BindingPanel
                : tab == AppearanceTab ? AppearancePanel
                : tab == NetworkTab ? NetworkPanel
                : tab == LanTab ? LanPanel
                : tab == MaintenanceTab ? MaintenancePanel
                : GeneralPanel;
            foreach (var panel in new[] { GeneralPanel, StartupPanel, BindingPanel, AppearancePanel, NetworkPanel, LanPanel, MaintenancePanel })
                panel.Visibility = panel == selected ? Visibility.Visible : Visibility.Collapsed;
            if (tab == LanTab) LoadLanSettings();
            if (tab == NetworkTab)
                UpdateChannelState.Text = CloudUpdater.IncludesExperimentalUpdates
                    ? "测试版推送与下载 · 已开启" : "测试版推送与下载 · 已关闭";
            SettingsHeading.Text = (string)tab.Content;
            if (IsVisible && Window.GetWindow(this) is MainWindow main)
                main.RevealSection(selected);
        }

        private void ManageChannel_Click(object sender, RoutedEventArgs e) =>
            (Window.GetWindow(this) as MainWindow)?.ReturnToModuleRepository(ExperimentalModule.Id);

        private void ShowLog_Click(object sender, RoutedEventArgs e)
        {
            ShowSettingsSection(MaintenanceTab);
            _ = Dispatcher.InvokeAsync(() => LogCard.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void RefreshAppearance()
        {
            var settings = App.Config?.Settings;
            if (settings == null) return;
            CardTransparencySlider.Value = settings.CardTransparency;
            GlassFrostSlider.Value = settings.GlassFrost;
            DesktopClickParticles.IsChecked = settings.DesktopClickParticles;
            DesktopGlassMotion.IsChecked = settings.DesktopGlassMotion;
            ThemeCardCheck.IsChecked = settings.DesktopThemeCards;
            ThemeCardCheck.IsEnabled = !settings.DesktopLightweight || ThemeManager.Palette.IsMoon;
            LightweightCheck.IsChecked = settings.DesktopLightweight;
            CompactCheck.IsChecked = settings.DesktopCompact;
            foreach (var control in new Control[] { CardTransparencySlider, GlassFrostSlider, DesktopGlassMotion, DesktopClickParticles })
                control.IsEnabled = !settings.DesktopLightweight;
            ThemeFollowSystem.IsChecked = settings.ThemeMode == 0;
            ThemeLightMode.IsChecked = settings.ThemeMode == 1;
            ThemeDarkMode.IsChecked = settings.ThemeMode == 2;
            foreach (var theme in _desktopThemeChoices)
                theme.IsChecked = (string)theme.Tag == ThemeManager.Palette.Id;

            int tier = Math.Clamp(settings.EffectTier, 0, 2);
            EffectHigh.IsChecked = tier == 0;
            EffectMedium.IsChecked = tier == 1;
            EffectLow.IsChecked = tier == 2;
            EffectTierHint.Text = tier switch
            {
                0 => "分层动态 · 各层画面独立运动",
                1 => "轻量动态 · 减少动画和刷新次数",
                _ => "静态背景 · 点击粒子单独设置"
            };
        }

        private void AddThemeChoices(Panel host, IEnumerable<DesktopPalette> palettes)
        {
            foreach (DesktopPalette palette in palettes)
            {
                var artwork = new DesktopArtwork { ThemeId = palette.Id, Region = "Preview" };
                bool featured = host == ThemeFeaturedChoices;
                var preview = new Grid { Height = featured ? 90 : palette.IsPlain ? 32 : 68 };
                preview.Children.Add(artwork);
                preview.SizeChanged += (_, _) => artwork.Clip = new RectangleGeometry(new Rect(preview.RenderSize), 8, 8);
                var check = new TextBlock
                {
                    Text = "\uE73E", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                check.SetResourceReference(TextBlock.ForegroundProperty, "WindowBackground");
                preview.Children.Add(new Border { Style = (Style)FindResource("ThemePreviewCheck"), Child = check });

                string tone = palette.Dark ? "深色" : "浅色";
                var mode = new TextBlock { Text = tone, FontSize = 11, Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center };
                mode.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                DockPanel.SetDock(mode, Dock.Right);
                var caption = new DockPanel { Margin = new Thickness(4, 5, 4, 2) };
                caption.Children.Add(mode);
                caption.Children.Add(new TextBlock { Text = palette.Name, FontSize = featured ? 14 : 12,
                    FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                var tile = new StackPanel();
                tile.Children.Add(preview);
                tile.Children.Add(caption);

                string label = featured ? $"{palette.StyleName} · {palette.Name} · {tone}" : $"{palette.Name} · {tone}";
                var choice = new RadioButton { Content = tile, Tag = palette.Id, ToolTip = label,
                    GroupName = "DesktopPalette", Style = (Style)FindResource("ThemePreviewChoice") };
                System.Windows.Automation.AutomationProperties.SetAutomationId(choice, "Theme_" + palette.Id);
                System.Windows.Automation.AutomationProperties.SetName(choice, label);
                choice.Checked += DesktopTheme_Checked;
                host.Children.Add(choice);
                _desktopThemeChoices.Add(choice);
            }
        }

        private void DesktopMode_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out int mode)
                || App.Config?.Settings is not { } settings || settings.ThemeMode == mode) return;
            // 兼容升级前分别保存了两套插画的配置。
            if (ThemeManager.Palette.Partner is { } partner) SetThemeId(settings, partner);
            settings.ThemeMode = mode;
            SaveAppearance();
        }

        private static void SetThemeId(AppSettings settings, DesktopPalette palette)
        {
            if (palette.Dark) settings.DarkThemeId = palette.Id;
            else settings.LightThemeId = palette.Id;
        }

        private void DesktopTheme_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton { Tag: string id } || id == ThemeManager.Palette.Id
                || DesktopPalette.Find(id) is not { } palette || App.Config?.Settings is not { } settings) return;
            SetThemeId(settings, palette);
            if (palette.Partner is { } partner) SetThemeId(settings, partner);
            if (palette.Dark != ThemeManager.IsDark) settings.ThemeMode = palette.Dark ? 2 : 1;
            SaveAppearance();
        }

        private void EffectTier_Checked(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out int tier)) return;
            if (App.Config?.Settings is not { } settings || settings.EffectTier == tier) return;
            settings.EffectTier = tier;
            SaveAppearance();
            ThemeManager.RefreshEffects();
        }

        private void CardTransparency_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            int transparency = (int)Math.Round(e.NewValue);
            if (!IsLoaded || App.Config.Settings.CardTransparency == transparency) return;
            App.Config.Settings.CardTransparency = transparency;
            if (Window.GetWindow(this) is MainWindow mainWindow) mainWindow.PreviewCardTransparency();
            _cardTransparencyChanged = true;
            if (!_draggingCardTransparency) SaveCardTransparency();
        }

        private void SaveCardTransparency()
        {
            if (!_cardTransparencyChanged) return;
            _cardTransparencyChanged = false;
            ConfigStore.Save(App.Config);
        }

        private void GlassFrost_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            int radius = (int)Math.Round(e.NewValue);
            if (!IsLoaded || App.Config.Settings.GlassFrost == radius) return;
            App.Config.Settings.GlassFrost = radius;
            if (Window.GetWindow(this) is MainWindow mainWindow) mainWindow.RefreshGlassAppearance();
            _glassFrostChanged = true;
            if (!_draggingGlassFrost) SaveGlassFrost();
        }

        private void SaveGlassFrost()
        {
            if (!_glassFrostChanged) return;
            _glassFrostChanged = false;
            ConfigStore.Save(App.Config);
        }

        private void DesktopLayout_Click(object sender, RoutedEventArgs e)
        {
            var settings = App.Config.Settings;
            settings.DesktopThemeCards = ThemeCardCheck.IsChecked == true;
            settings.DesktopLightweight = LightweightCheck.IsChecked == true;
            settings.DesktopCompact = CompactCheck.IsChecked == true;
            SaveAppearance();
            ThemeManager.RefreshEffects();
        }

        private void DesktopGlassMotion_Click(object sender, RoutedEventArgs e)
        {
            App.Config.Settings.DesktopGlassMotion = DesktopGlassMotion.IsChecked == true;
            SaveAppearance();
        }

        private void DesktopClickParticles_Click(object sender, RoutedEventArgs e)
        {
            App.Config.Settings.DesktopClickParticles = DesktopClickParticles.IsChecked == true;
            ConfigStore.Save(App.Config);
            if (Window.GetWindow(this) is MainWindow mainWindow) mainWindow.RefreshGlassAppearance();
        }

        private static void SaveAppearance()
        {
            ConfigStore.Save(App.Config);
            ThemeManager.Apply();
        }

        /// <summary>
        /// Broker 服务被安装 / 更新后，重新检测并刷新状态栏。
        ///
        /// ★ 用户实测：「安装服务后状态没刷新」——
        ///   服务已经换成新版（日志 SERVICE_RUNNING），
        ///   但设置页那段文字还停在"服务版本 2.17.12.0 低于最低要求 2.17.13.0"，
        ///   因为这里从来没订阅过服务更新事件，只能等手动点「重新检测」。
        /// </summary>
        private void OnBrokerServiceUpdatedForUi()
        {
            try
            {
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        Services.LogBus.Info("检测到 Broker 服务已更新", "正在重新检测通道状态");
                        await DetectAsync();
                    }
                    catch (Exception ex) { App.AppendErrorLog("OnBrokerServiceUpdatedForUi", ex); }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch { }
        }

        private static string ManualFolder => Path.Combine(AppIdentity.ExeDir, LanAgentHost.FolderName);

        private void OpenManualAgentFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!File.Exists(Path.Combine(ManualFolder, "SoulLink.Agent.exe")))
                    throw new IOException("手动代理文件夹不完整，请从当前版本的完整安装包补齐。");
                Process.Start(new ProcessStartInfo(ManualFolder) { UseShellExecute = true });
            }
            catch (Exception ex) { ThemedMessage.Info(Window.GetWindow(this), "无法打开手动代理文件夹", ex.Message); }
        }

        private void LoadLanSettings()
        {
            var settings = App.Config.Settings;
            if (!string.IsNullOrEmpty(settings.LanAgentListenAddress)) LanAddress.Text = settings.LanAgentListenAddress;
            if (string.IsNullOrEmpty(LanPort.Text)) LanPort.Text = settings.LanAgentPort.ToString();
            var selectedId = (LanAccount.SelectedItem as Account)?.Id;
            var eligible = AccountScope.Accounts().Where(account => !AccountScope.UsesLocalDelivery(account)).ToArray();
            if (LanAccount.ItemsSource is not Account[] current || !current.SequenceEqual(eligible))
                LanAccount.ItemsSource = eligible;
            LanAccount.SelectedItem = eligible.FirstOrDefault(a => a.Id == selectedId) ?? eligible.FirstOrDefault();
            ShowLanStatus();
        }

        private void LanSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LanPrograms == null) return;
            if (string.IsNullOrEmpty(App.Config.Settings.LanAgentListenAddress) &&
                (string.IsNullOrEmpty(LanAddress.Text) || LanAddress.Text == LanAddress.Tag as string))
            {
                string suggested = LanAgentHost.SuggestAddress((LanAccount.SelectedItem as Account)?.RdpHost);
                LanAddress.Tag = suggested;
                LanAddress.Text = suggested;
            }
            LanPrograms.Clear();
            LanLogDirectory.Clear();
            ShowLanStatus();
        }

        private void ShowLanStatus()
        {
            if (LanStatus == null) return;
            var account = LanAccount.SelectedItem as Account;
            LanUnpair.IsEnabled = account?.LanAgentBinding?.Length == 64;
            LanExportPairing.IsEnabled = account != null && !RdpSessionOperation.IsLocalHost(account.RdpHost);
            LanStatus.Text = account == null ? "请先在「账号与会话」添加被控端账号并保存其 RDP 地址。"
                : account.LanAgentBinding == "revoked" ? "配对已解除。重新导出配对文件后可恢复此远端账号。"
                : !LanUnpair.IsEnabled ? "此账号尚未配对。"
                : LanAgentHost.ListenFailure.Length > 0 ? "控制端未能启动局域网监听，" + LanAgentHost.ListenFailure
                : (LanAgentHost.Online(account.Id) ? "已配对 · 被控端代理在线。" : "已配对 · 等待被控端代理连接。") + LanAgentHost.CheckTime(account.Id);
        }

        private void RefreshLanStatus_Click(object sender, RoutedEventArgs e)
        {
            LanAgentHost.StartConfigured();
            ShowLanStatus();
        }

        private void ExportLanPairing_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (LanAccount.SelectedItem is not Account account) throw new ArgumentException("请选择被控端的目标账号。");
                if (!App.Config.Accounts.Contains(account) || !AccountScope.IsAllowed(account) ||
                    RdpSessionOperation.IsLocalHost(account.RdpHost))
                    throw new ArgumentException("请先在中控台保存此账号的远端 RDP 地址。");
                if (!int.TryParse(LanPort.Text, out var port)) throw new ArgumentException("请输入有效的监听端口。");
                if (account.LanAgentBinding?.Length == 64 && !Dialogs.Confirm("重新配对会使这个账号原来的配对文件失效。继续吗？", "重新配对", true)) return;
                var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择已复制的手动代理文件夹，保存此账号的局域网配对文件" };
                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(dialog.FolderName)).Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(ManualFolder)), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("请先将手动代理文件夹复制一份，再选择副本保存账号专用配对文件。");
                string path = Path.Combine(dialog.FolderName, LanAgentHost.PairingFile);
                if (File.Exists(path) && !Dialogs.Confirm("这个文件夹已包含账号配对文件，是否替换？", "替换配对文件", true)) return;
                var programs = LanPrograms.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                LanAgentHost.ExportPairing(account, LanAddress.Text.Trim(), port, LanLogDirectory.Text, programs, path);
                ShowLanStatus();
                LanStatus.Text = "配对文件已保存。将它和手动代理一起复制到被控端，在 " + account.EffectiveRdpUserName + " 的 Windows 会话中运行 SoulLink.Agent.exe。";
            }
            catch (Exception ex) { LanStatus.Text = "导出失败：" + ex.Message; }
        }

        private void UnpairLanAgent_Click(object sender, RoutedEventArgs e)
        {
            if (LanAccount.SelectedItem is not Account account || !Dialogs.Confirm(
                "解除后被控端的配对文件将失效，此远端账号的快捷动作会停止。继续吗？", "解除配对", true)) return;
            try { LanAgentHost.Unpair(account); ShowLanStatus(); }
            catch (Exception ex) { LanStatus.Text = "解除失败：" + ex.Message; }
        }
        private async void Redetect_Click(object sender, RoutedEventArgs e) => await DetectAsync();

        private void RestartAsAdmin_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string exe = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(exe)) return;

                using var current = Process.GetCurrentProcess();
                var psi = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" };
                psi.ArgumentList.Add(App.ElevatedRestartWaitSwitch);
                psi.ArgumentList.Add(current.Id.ToString(CultureInfo.InvariantCulture));
                psi.ArgumentList.Add(current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("--page");
                psi.ArgumentList.Add("settings");
                psi.ArgumentList.Add("--show");
                psi.ArgumentList.Add("--identity=" + AppIdentity.Name);
                using var process = Process.Start(psi);
                if (process == null)
                {
                    ShowDeliveryResult("无法启动管理员实例，请重试。", "RoseBrush");
                    return;
                }

                // 交给新的管理员实例，本进程退出
                if (Application.Current is App app) app.ExitApp();
            }
            catch (Exception ex)
            {
                LogBus.Error("无法以管理员身份重启", ex.Message);
                ShowDeliveryResult("无法以管理员身份重启 · " + ex.Message, "RoseBrush");
            }
        }

        // ── 账号 ─────────────────────────────────────────────────────────────

        private void ChangePwd_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is not AccountVm vm) return;
            var dlg = new PasswordWindow(vm.UserName) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true)
            {
                ConfigStore.SetPassword(vm.Model, dlg.Password);
                ConfigStore.Save(App.Config);
                RefreshAccounts();
                LogBus.Ok("已更新 " + vm.UserName + " 的密码。");
            }
        }
        private void ChangeHost_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is not AccountVm vm) return;

            var dlg = new RdpAddressWindow(vm.Model)
            {
                Owner = Window.GetWindow(this)
            };
            if (dlg.ShowDialog() == true)
            {
                ConfigStore.Save(App.Config);
                RefreshAccounts();
                LogBus.Ok("已更新 " + vm.UserName + " 的 RDP 地址",
                    string.IsNullOrWhiteSpace(vm.Model.RdpHost) ? "留空 = 自动探测" : vm.Model.RdpHost);
            }
        }

        private void RemoveAccount_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is not AccountVm vm) return;
            if (!Dialogs.RemoveConnection(vm.Model)) return;
            RefreshAccounts();
            if (Application.Current?.MainWindow is MainWindow main)
                main.ConsoleView.OnAccountsRemoved(vm.Model);
            Dialogs.OfferRemovedAccountCleanup(vm.Model.UserName, vm.Model);
        }

        // ── 选项 ─────────────────────────────────────────────────────────────

        private void Option_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            App.Config.Settings.MinimizeToTray = TrayCheck.IsChecked == true;
            App.Config.Settings.StartInTray = StartInTrayCheck.IsChecked == true;

            App.Config.Settings.AllowRemoteInvoke = RemoteCheck.IsChecked == true;
            App.Config.Settings.AllowCurrentSessionFallback = FallbackCheck.IsChecked == true;
            App.Config.Settings.OnlyAutomationAccounts = OnlyAutomationCheck.IsChecked == true;

            // ★ 2.21.0：备份保留次数。空 = 0 = 不限制。
            App.Config.Settings.BgiBackupKeep = ReadBackupKeep();
            // ★ 2.21.2：缓存保留天数。空 = 0 = 不限制。
            App.Config.Settings.RouteCacheKeepDays = ReadCacheKeepDays();

            ConfigStore.Save(App.Config);
            RefreshAccounts(); RebuildBgiPathList(); _ = RefreshAutoStartAsync();
            if (Application.Current?.MainWindow is MainWindow window)
            {
                window.LaunchView.Activate();
                if (window.FindName(nameof(window.DataCenterView)) is DataCenterPage { IsVisible: true } page) page.Activate();
                window.ConsoleView.RebuildUserList();
            }
        }

        // ── 配置 ─────────────────────────────────────────────────────────────

        // ── 开机自启 ────────────────────────────────────────────────────────

        private bool _autoStartBusy;
        private bool _startupUpdateSaving;

        private async void StartupUpdateSave_Click(object sender, RoutedEventArgs e)
        {
            if (_loading || _autoStartBusy || _startupUpdateSaving) return;
            var config = App.Config;
            var settings = config.Settings;
            var previous = (settings.CheckUpdatesBeforeAutoConnect, settings.StartupUpdateTimeoutSeconds, settings.StartupRdpSpacingSeconds);
            bool enabled = StartupUpdateCheck.IsChecked == true;
            int timeout = previous.StartupUpdateTimeoutSeconds;
            int spacing = previous.StartupRdpSpacingSeconds;
            if (enabled && !TryReadStartupSeconds(StartupUpdateTimeoutBox, AppSettings.MinimumStartupUpdateTimeoutSeconds,
                    AppSettings.MaximumStartupUpdateTimeoutSeconds, "更新检查限时", out timeout)) return;
            if (!TryReadStartupSeconds(StartupRdpSpacingBox, AppSettings.MinimumStartupRdpSpacingSeconds,
                    AppSettings.MaximumStartupRdpSpacingSeconds, "RDP 启动间隔", out spacing)) return;

            _startupUpdateSaving = true;
            try
            {
                if (previous != (enabled, timeout, spacing))
                {
                    StartupUpdateStatus.Text = "正在保存自启设置…";
                    (settings.CheckUpdatesBeforeAutoConnect, settings.StartupUpdateTimeoutSeconds, settings.StartupRdpSpacingSeconds) =
                        (enabled, timeout, spacing);
                    try { await ConfigStore.SaveConfirmedAsync(config); }
                    catch (Exception error)
                    {
                        (settings.CheckUpdatesBeforeAutoConnect, settings.StartupUpdateTimeoutSeconds, settings.StartupRdpSpacingSeconds) = previous;
                        App.AppendErrorLog("StartupUpdatePreference", error);
                        StartupUpdateStatus.Text = "未能保存自启设置。请检查配置目录权限后重试。";
                        return;
                    }
                }

                if (!ReferenceEquals(config, App.Config)) return;
                if (!enabled)
                {
                    StartupUpdateStatus.Text = $"已保存，下次启动时自动连接 RDP 的间隔为 {spacing} 秒。自启时不优先检查更新。";
                    return;
                }

                ++_autoStartRead;
                StartupUpdateStatus.Text = "正在核对登录计划任务…";
                var marker = await AutoStart.EnsureLoginTaskMarkerAsync(Environment.ProcessPath ?? "");
                if (!ReferenceEquals(config, App.Config)) return;
                ++_autoStartRead;
                ShowAutoStart(marker);
                StartupUpdateStatus.Text = marker switch
                {
                    AutoStart.MarkerStatus.Current when CloudUpdater.IsDevelopmentBuild =>
                        "已保存。DEV 主程序由开发构建更新，登录时仅检查已选模块。",
                    AutoStart.MarkerStatus.Current => "已保存并核实登录任务。下次主用户登录时将优先检查更新。",
                    AutoStart.MarkerStatus.NeedsMarker => "已保存，但登录任务仍缺少自启标记。请重新保存自启设置。",
                    AutoStart.MarkerStatus.Disabled => "已保存。计划任务未开启，启用开机自启后才能在登录时检查更新。",
                    AutoStart.MarkerStatus.WrongUser => "已保存。旧任务未绑定主用户，请在上方改为主用户启动。",
                    _ => "已保存。未能核实现有登录任务，请重新检查开机自启。",
                };
            }
            finally { _startupUpdateSaving = false; }
        }

        private bool TryReadStartupSeconds(TextBox input, int minimum, int maximum, string label, out int seconds)
        {
            if (int.TryParse(input.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) &&
                seconds >= minimum && seconds <= maximum) return true;
            StartupUpdateStatus.Text = $"{label}请输入 {minimum} 到 {maximum} 秒之间的整数。";
            input.Focus();
            return false;
        }

        private int _autoStartRead;
        private AutoStart.MarkerStatus _shownAutoStart = AutoStart.MarkerStatus.Unverified;

        private async Task RefreshAutoStartAsync()
        {
            RefreshStartupRdpRows();
            if (_autoStartBusy) return;
            int read = ++_autoStartRead;
            AutoStartButton.IsEnabled = false;
            var status = await AutoStart.InspectLoginTaskAsync(Environment.ProcessPath ?? "");
            if (read == _autoStartRead && !_autoStartBusy) ShowAutoStart(status);
        }

        private void ShowAutoStart(AutoStart.MarkerStatus status)
        {
            if (_shownAutoStart != status) StartupUpdateStatus.Text = "";
            _shownAutoStart = status;
            (AutoStartButtonText.Text, AutoStartStatus.Text) = status switch
            {
                AutoStart.MarkerStatus.Disabled => ("启用开机自启", "计划任务未开启，登录时不会自动启动。"),
                AutoStart.MarkerStatus.WrongUser => ("改为主用户启动", "旧任务的登录触发者或运行账户与主用户不符，请更新为主用户。"),
                AutoStart.MarkerStatus.NeedsMarker =>
                    ("关闭开机自启", "旧任务可启动程序，但缺少登录标记。勾选下方选项并保存自启设置可修复。"),
                AutoStart.MarkerStatus.Current =>
                    ("关闭开机自启", "计划任务已开启，主用户登录时启动。"),
                _ => ("重新检查", "未能核实登录计划任务，请检查任务计划程序及当前权限。")
            };
            AutoStartButton.IsEnabled = true;
        }

        private StartupRdpRows? _startupRdpRows;
        private long _startupRdpRender;
        private readonly Dictionary<string,NativeAuthorizationResult> _startupNativeFeedback=new(StringComparer.Ordinal);
        private readonly Dictionary<string,long> _startupNativeEvent=new(StringComparer.Ordinal);
        private readonly System.Threading.SemaphoreSlim _startupPreferenceSave = new(1);
        private string? _startupPreferenceError;

        private async void RefreshStartupRdpRows()
        {
            long paint=++_startupRdpRender;
            try
            {
                var console=(Application.Current?.MainWindow as MainWindow)?.ConsoleView;
                var accounts=AccountScope.Accounts(App.Config).Where(a => !AccountScope.IsPrimaryUser(a)).ToArray();
                var requested=(App.Config.Settings.AutoConnectAccountIds??new List<string>()).ToHashSet(StringComparer.Ordinal);
                Bind();
                if (console == null) return;
                await Task.WhenAll(accounts.Where(a => a.RdpBackend == RdpClientBackend.SoulLink && requested.Contains(a.Id))
                    .Select(console.RestoreNativeStartupTrustAsync));
                if (paint != _startupRdpRender || Dispatcher.HasShutdownStarted) return;
                Bind();

                void Bind()
                {
                    _startupRdpRows ??= new StartupRdpRows(AutoConnectList, AutoConnectStatus, ChangeAutoConnectIntent,
                        id => {
                            if (Application.Current?.MainWindow is MainWindow window) window.OpenRdpUserSettings(id);
                        });
                    _startupRdpRows.Bind(accounts.Select(account =>
                    {
                        bool native = account.RdpBackend == RdpClientBackend.SoulLink;
                        bool configured = requested.Contains(account.Id);
                        bool authorized = native && configured && console?.HasSavedNativeStartupTrust(account) == true;
                        var status = StartupRdpStatus.Classify(native, RdpBackendPolicy.UsesLegacy(account),
                            RdpConsole.UsesLocalSession(account), ManualAgentMode.Enabled, account.RdpBackend == RdpClientBackend.FreeRdp,
                            RdpConsole.FreeRdpAvailableFor(account), authorized);
                        if (status == StartupRdpAvailability.SoulLinkPending && configured)
                        {
                            if (_startupNativeFeedback.TryGetValue(account.Id, out var outcome) &&
                                outcome == NativeAuthorizationResult.PeerChanged)
                                status = StartupRdpAvailability.SoulLinkRecheck;
                            else if (console?.NativeStartupNeedsOptIn(account) == true)
                                status = StartupRdpAvailability.SoulLinkExplicitOptIn;
                        }
                        return new StartupRdpItem(account.Id, account.Caption + "（" + account.UserName + "）", status, configured, native);
                    }).ToArray());
                    if (_startupPreferenceError is { } error) AutoConnectStatus.Text = error;
                }
            }
            catch(Exception){ } // previewing saved authorization never initiates a connection
        }

        private void ChangeAutoConnectIntent(string id,bool selected)
        {
            if(!_loading)_=ChangeAutoConnectIntentAsync(id,selected);
        }

        internal async Task<NativeAuthorizationResult?> ChangeAutoConnectIntentAsync(string id,bool selected)
        {
            var config = App.Config;
            var matches=AccountScope.Accounts(config).Where(a=>string.Equals(a.Id,id,StringComparison.Ordinal)).Take(2).ToArray();
            if(matches.Length!=1 || AccountScope.IsPrimaryUser(matches[0]))return null;
            var account=matches[0];
            var console=(Application.Current?.MainWindow as MainWindow)?.ConsoleView;
            long sequence=++_startupRdpRender;
            _startupNativeEvent[id]=sequence;
            bool Current() => ReferenceEquals(config, App.Config) &&
                _startupNativeEvent.TryGetValue(id, out long still) && still == sequence &&
                AccountScope.Accounts(config).Contains(account) && !AccountScope.IsPrimaryUser(account);
            await _startupPreferenceSave.WaitAsync();
            try
            {
                if (!Current()) return null;
                _startupPreferenceError = null;
                var previous = config.Settings.AutoConnectAccountIds;
                var ids = new List<string>(previous ?? []);
                // A durable preference never grants native permission on its own.
                if (ids.Contains(id, StringComparer.Ordinal) != selected)
                {
                    if (selected) ids.Add(id);
                    else ids.RemoveAll(value => string.Equals(value, id, StringComparison.Ordinal));
                    config.Settings.AutoConnectAccountIds = ids;
                    try { await ConfigStore.SaveConfirmedAsync(config); }
                    catch (Exception error)
                    {
                        if (ReferenceEquals(config.Settings.AutoConnectAccountIds, ids))
                            config.Settings.AutoConnectAccountIds = previous;
                        App.AppendErrorLog("StartupRdpPreference", error);
                        _startupPreferenceError = "未能保存启动勾选，已恢复上次设置。请检查配置目录权限。";
                        console?.RefreshAccountAutoConnectCheck();
                        RefreshStartupRdpRows();
                        return NativeAuthorizationResult.Unavailable;
                    }
                    if (ReferenceEquals(config, App.Config)) ConsolePage.LogRdpIntent(account, "startup-settings", "saved");
                }
            }
            finally { _startupPreferenceSave.Release(); }
            if (!Current()) return null;
            if(account.RdpBackend!=RdpClientBackend.SoulLink || console==null)
            {
                console?.RefreshAccountAutoConnectCheck();
                RefreshStartupRdpRows();
                return null;
            }
            var result=await console.SetNativeStartupIntentFromUserAsync(account,selected);
            if (!Current()) return null;
            _startupNativeFeedback[id]=result;
            console.RefreshAccountAutoConnectCheck();
            RefreshStartupRdpRows();
            return result;
        }


        private async void AutoStart_Click(object sender, RoutedEventArgs e)
        {
            if (_autoStartBusy || _startupUpdateSaving) return;
            _autoStartBusy = true;
            AutoStartButton.IsEnabled = false;
            try
            {
                string exe = Environment.ProcessPath ?? "";
                var status = await AutoStart.InspectLoginTaskAsync(exe);
                // If the registration changed since rendering, show the actual action first.
                if (status != _shownAutoStart || status == AutoStart.MarkerStatus.Unverified)
                {
                    ShowAutoStart(status);
                    return;
                }
                bool enable = status is AutoStart.MarkerStatus.Disabled or AutoStart.MarkerStatus.WrongUser;
                AutoStartStatus.Text = enable ? "正在设置主用户登录时启动…" : "正在关闭…";
                var (ok, message) = enable ? await AutoStart.EnableAsync(exe) : await AutoStart.DisableAsync();
                ShowAutoStart(await AutoStart.InspectLoginTaskAsync(exe));
                if (!ok) AutoStartStatus.Text = message;
            }
            catch (Exception ex) { AutoStartStatus.Text = "操作失败：" + ex.Message; }
            finally
            {
                _autoStartBusy = false;
                AutoStartButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// 显示数据目录位置与占用。
        ///
        /// ★ 2.20.0：数据目录从 %LOCALAPPDATA% 改到 exe 同目录下。
        ///   老用户的旧数据仍在 C 盘旧位置，这里主动提示，并给出旧目录路径，
        ///   免得用户以为配置丢了。
        /// </summary>
        private void ShowDataDirInfo()
        {
            try
            {
                string dir = AppIdentity.DataDir;
                if (AppIdentity.IsPortable)
                {
                    DataDirModeText.Text = "数据目录：程序所在文件夹（便携模式）";
                }
                else
                {
                    DataDirModeText.Text =
                        "数据目录：%LOCALAPPDATA%（程序目录不可写，已自动回退）。"
                        + "想放到程序旁边请把 SoulLink 移到有写权限的文件夹。";
                }

                // 占用统计：BGI 备份 + 路线更新备份（两个都会无限增长）
                try
                {
                    int keep = App.Config.Settings.BgiBackupKeep;
                    long bgi = Services.BgiUpdater.GetBackupSize();
                    long route = 0;
                    try { route = Services.RouteUpdater.GetBackupSize(); } catch { }

                    long cache = 0;
                    try { cache = Services.RouteUpdater.GetCacheSize(); } catch { }

                    string mode = keep > 0 ? ("保留最近 " + keep + " 次") : "不限制";
                    int days = App.Config.Settings.RouteCacheKeepDays;
                    string cacheMode = days > 0 ? (days + " 天") : "不限制";

                    string txt = "BGI 备份 " + FormatSize(bgi) + "（" + mode + "）"
                               + "   ·   路线备份 " + FormatSize(route) + "（" + mode + "）"
                               + "   ·   包缓存 " + FormatSize(cache) + "（" + cacheMode + "）";
                    StorageUsageText.Text = txt;
                }
                catch { StorageUsageText.Text = ""; }

                // 旧数据迁移：只在「旧目录有数据」且「新旧不是同一个位置」时显示
                try
                {
                    var plan = Services.DataMigration.Inspect();
                    if (plan.CanMigrate)
                    {
                        LegacyDataHint.Text = plan.LegacyDir + "\n"
                            + "共 " + plan.LegacyFiles.ToString("N0") + " 个文件 / "
                            + Services.DataMigration.FormatSize(plan.LegacyBytes) + "。\n"
                            + "复制到当前数据目录（不会删除旧数据，也不会覆盖已存在的文件）。";
                        LegacyDataPanel.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        LegacyDataPanel.Visibility = Visibility.Collapsed;
                    }
                }
                catch { LegacyDataPanel.Visibility = Visibility.Collapsed; }

                // 备份保留次数（空 = 不限制）
                try
                {
                    int keep = App.Config.Settings.BgiBackupKeep;
                    BackupKeepBox.Text = keep > 0 ? keep.ToString() : "";
                }
                catch { }

                // 路线包缓存保留天数（空 = 不限制）
                try
                {
                    int days = App.Config.Settings.RouteCacheKeepDays;
                    CacheKeepBox.Text = days > 0 ? days.ToString() : "";
                }
                catch { }
            }
            catch
            {
                DataDirModeText.Text = "";
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("F1") + " GB";
            if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("F1") + " MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            return bytes + " B";
        }

        /// <summary>
        /// 读取「备份保留次数」输入框。
        /// ★ 留空 = 0 = 不限制，这是用户明确要求的行为。
        /// </summary>
        private int ReadBackupKeep()
        {
            try
            {
                string t = (BackupKeepBox.Text ?? "").Trim();
                if (t.Length == 0) return 0;                 // 空 = 不限制
                if (int.TryParse(t, out int v) && v > 0) return v;
                return 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 备份保留次数输入框失焦时立即保存。
        /// ★ 不只依赖 Option_Changed：用户可能只改了个数字就切走，
        ///   不打任何开关的话那次修改就白填了。
        /// </summary>
        private void BackupKeepBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            try
            {
                int keep = ReadBackupKeep();
                if (App.Config.Settings.BgiBackupKeep != keep)
                {
                    App.Config.Settings.BgiBackupKeep = keep;
                    ConfigStore.Save(App.Config);
                }
            }
            catch { }
        }

        /// <summary>读取「缓存保留天数」。留空 = 0 = 不限制。</summary>
        private int ReadCacheKeepDays()
        {
            try
            {
                string t = (CacheKeepBox.Text ?? "").Trim();
                if (t.Length == 0) return 0;
                if (int.TryParse(t, out int v) && v > 0) return v;
                return 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 缓存天数输入框失焦即保存。
        /// ★ 和备份次数同理：用户可能只改个数字就切走。
        /// </summary>
        private void CacheKeepBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            try
            {
                int days = ReadCacheKeepDays();
                if (App.Config.Settings.RouteCacheKeepDays != days)
                {
                    App.Config.Settings.RouteCacheKeepDays = days;
                    ConfigStore.Save(App.Config);
                }
            }
            catch { }
        }

        /// <summary>手动清理路线包缓存（按天）。</summary>
        private void PruneCache_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                int days = ReadCacheKeepDays();
                if (days <= 0)
                {
                    MessageBox.Show(
                        "当前设置为「不限制」，不会自动清理缓存。\n\n"
                        + "如果确实想清理，请先在左边填入要保留的天数（比如 30）。",
                        "清理缓存", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                int n = Services.RouteUpdater.PruneCache(days);
                ShowDataDirInfo();
                MessageBox.Show(
                    n > 0 ? ("已清理 " + n + " 个超过 " + days + " 天的缓存文件。")
                          : ("没有超过 " + days + " 天的缓存文件。"),
                    "清理缓存", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("清理失败：" + ex.Message, "清理缓存",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>手动清理旧备份。</summary>
        private void PruneBackups_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                int keep = ReadBackupKeep();
                if (keep <= 0)
                {
                    MessageBox.Show(
                        "当前设置为「不限制」，不会自动清理任何备份。\n\n"
                        + "如果确实想清理，请先在左边填入要保留的次数（比如 3）。",
                        "清理旧备份", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                int nBgi = Services.BgiUpdater.PruneBackups(keep);
                int nRoute = 0;
                try { nRoute = Services.RouteUpdater.PruneBackups(keep); } catch { }

                ShowDataDirInfo();
                int total = nBgi + nRoute;
                MessageBox.Show(
                    total > 0
                        ? ("已清理 " + total + " 份旧备份（BGI " + nBgi + " 份，路线 " + nRoute + " 份），"
                           + "每项保留最近 " + keep + " 次。")
                        : ("没有需要清理的旧备份（每项保留最近 " + keep + " 次）。"),
                    "清理旧备份", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("清理失败：" + ex.Message, "清理旧备份",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>打开旧版数据目录，让用户先看一眼再决定是否迁移。</summary>
        private void OpenLegacy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = AppIdentity.LegacyConfigDir;
                if (System.IO.Directory.Exists(dir))
                    Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
                else
                    MessageBox.Show("旧数据目录已不存在：" + dir, "打开旧目录",
                        MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("打开失败：" + ex.Message, "打开旧目录",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// 把旧版数据迁移到当前数据目录。
        ///
        /// ★ 复制而非移动：旧数据保留，用户确认新的能用之后自己删。
        ///   宁可多占一份空间，也不能让用户丢失唯一一份数据。
        /// ★ 迁移在后台线程跑，完成后回到 UI 线程刷新并询问是否删旧目录。
        /// </summary>
        private async void MigrateLegacy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var plan = Services.DataMigration.Inspect();
                if (!plan.CanMigrate)
                {
                    MessageBox.Show(plan.Reason, "迁移", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var confirm = MessageBox.Show(
                    "将把以下数据复制到当前数据目录：\n\n"
                    + "来源：" + plan.LegacyDir + "\n"
                    + "目标：" + plan.TargetDir + "\n"
                    + "共 " + plan.LegacyFiles.ToString("N0") + " 个文件 / "
                    + Services.DataMigration.FormatSize(plan.LegacyBytes) + "\n\n"
                    + "· 复制，不移动：旧数据会保留\n"
                    + "· 不覆盖已存在的文件\n"
                    + "· 完成后可以自己决定是否删除旧目录\n\n"
                    + "现在开始吗？",
                    "迁移旧数据", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;

                MigrateProgressText.Visibility = Visibility.Visible;
                MigrateProgressText.Text = "正在准备…";

                var progress = new Progress<string>(s =>
                {
                    try { MigrateProgressText.Text = s; } catch { }
                });

                var result = await Task.Run(() =>
                    Services.DataMigration.Migrate(progress, System.Threading.CancellationToken.None));

                // ★ 2.21.1：迁移过来的老格式备份（目录形态）顺手转成 zip，
                //   否则「改压缩包」这个改动对老用户等于没生效。
                if (result.Ok)
                {
                    try
                    {
                        MigrateProgressText.Text = "正在把旧格式备份转成压缩包…";
                        string conv = await Task.Run(() =>
                            Services.DataMigration.ConvertNewDirBackups(progress,
                                System.Threading.CancellationToken.None));
                        if (!string.IsNullOrEmpty(conv)) result.Message += "\n" + conv;
                    }
                    catch { }
                }

                MigrateProgressText.Text = result.Message;
                ShowDataDirInfo();

                if (result.Ok)
                {
                    var clean = MessageBox.Show(
                        result.Message + "\n\n现在删除旧数据目录吗？\n"
                        + "（建议先重启程序确认配置都在，再删除）\n\n"
                        + "旧目录：" + plan.LegacyDir,
                        "迁移完成", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (clean == MessageBoxResult.Yes)
                    {
                        var del = Services.DataMigration.DeleteLegacy();
                        MessageBox.Show(del.Message, "删除旧数据",
                            MessageBoxButton.OK,
                            del.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
                        ShowDataDirInfo();
                    }
                }
                else
                {
                    MessageBox.Show(result.Message, "迁移失败",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("迁移出错：" + ex.Message, "迁移",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                try { MigrateProgressText.Visibility = Visibility.Collapsed; } catch { }
            }
        }

        private void OpenConfig_Click(object sender, RoutedEventArgs e)
        {
            string dir = ConfigStore.ConfigDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出配置（含加密后的密码）",
                FileName = "soullink-config-" + DateTime.Now.ToString("yyyyMMdd") + ".json",
                Filter = "JSON (*.json)|*.json"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var clean = new AppConfig
                {
                    Settings = App.Config.Settings,
                    Accounts = App.Config.Accounts,
                    Actions = App.Config.Actions
                };
                File.WriteAllText(dlg.FileName,
                    System.Text.Json.JsonSerializer.Serialize(clean,
                        new System.Text.Json.JsonSerializerOptions
                        {
                            WriteIndented = true,
                            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                        }),
                    new UTF8Encoding(false));
                LogBus.Ok("配置已导出到 " + dlg.FileName);
            }
            catch (Exception ex) { LogBus.Error("导出失败：" + ex.Message); }
        }

        private void Import_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "导入配置", Filter = "JSON (*.json)|*.json" };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var cfg = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(dlg.FileName),
                    new System.Text.Json.JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                    });
                if (cfg == null) { LogBus.Error("配置文件内容无效。"); return; }

                App.Config.Accounts = cfg.Accounts ?? new List<Account>();
                App.Config.Actions = cfg.Actions ?? new List<ActionItem>();
                ConfigStore.Save(App.Config);

                RefreshAccounts();
                LogBus.Ok("配置已导入：" + App.Config.Accounts.Count + " 个账号，" +
                          App.Config.Actions.Count + " 个动作。");
            }
            catch (Exception ex) { LogBus.Error("导入失败：" + ex.Message); }
        }

        private void OpenReadme_Click(object sender, RoutedEventArgs e) => ReadmeWindow.ShowFor(Window.GetWindow(this));

        private void ClearLog_Click(object sender, RoutedEventArgs e)
        {
            LogBus.Entries.Clear();
        }

        private async void OpenLogFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = await Task.Run(() =>
                {
                    App.MaintainLogs();
                    return Directory.CreateDirectory(ApplicationLog.RootDirectory).FullName;
                });
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Dialogs.Info(ex.Message, "无法打开日志文件夹");
            }
        }

    }

    public class AccountVm
    {
        public Account Model { get; }
        public AccountVm(Account model) { Model = model; }

        /// <summary>账号行右侧显示的 RDP 地址摘要。</summary>
        public string RdpState => string.IsNullOrWhiteSpace(Model.RdpHost)
            ? "地址 自动"
            : Model.RdpHost + ":" + (Model.RdpPort > 0 ? Model.RdpPort : 3389);
        public string UserName => Model.UserName;
        public string PwdState => !string.IsNullOrEmpty(ConfigStore.GetPassword(Model)) ? "已加密保存" :
            string.IsNullOrEmpty(Model.PasswordCipher) ? "（未保存密码）" : "当前 Windows 用户无法解密，请重新保存密码";
    }
}
