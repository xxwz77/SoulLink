using System;
using SoulLink.Controls;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Threading.Tasks;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.Services;
using SoulLink.Theme;

namespace SoulLink.Views
{
    internal static class VisualTreeExtensions
    {
        public static System.Collections.Generic.IEnumerable<T> FindChildren<T>(this DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T found) yield return found;
                foreach (var nested in child.FindChildren<T>()) yield return nested;
            }
        }
    }

    public partial class MainWindow : Window
    {
        private readonly Dictionary<string, UIElement> _pages = new Dictionary<string, UIElement>();
        internal RunLogPage RunLogView => DataCenterView.RunLogView;
        internal DataCenterPage DataCenterView => PageView<DataCenterPage>(PageDataCenter, nameof(DataCenterView));
        internal RemoteAdminPage RemoteView => PageView<RemoteAdminPage>(PageRemote, nameof(RemoteView));
        internal ProcessPage ProcsView => PageView<ProcessPage>(PageProcs, nameof(ProcsView));
        internal CliPage CliView => PageView<CliPage>(PageCli, nameof(CliView));
        internal MiyousheModulePage MiyousheModuleView => PageView<MiyousheModulePage>(PageMiyoushe, nameof(MiyousheModuleView));
        internal MessageCenterPage MessageCenterView => PageView<MessageCenterPage>(PageMessages, nameof(MessageCenterView));
        internal ExceptionFeedbackPage FeedbackView => PageView<ExceptionFeedbackPage>(PageFeedback, nameof(FeedbackView));

        private T PageView<T>(Grid host, string name) where T : FrameworkElement, new()
        {
            if (host.Children.Count != 0) return (T)host.Children[0];
            var view = new T { Name = name };
            RegisterName(name, view);
            host.Children.Add(view);
            return view;
        }
        private readonly MainPageCards _mainPageCards = new();
        private ISoulLinkDesktopPlugin? _localRouteModule;
        private bool _localRouteActive;
        private bool _showLocalRoutes = true;
        private bool _allowCloseForExit;
        private bool _initialized;
        private bool _suppressNav;
        private AutomationScheduler? _automationScheduler;
        private LegacyAutomationProfileWindow? _legacyProfileEditor;
        private SoulLink.Services.OwnedOverlayWindow? _navOverlayWindow;
        private bool _navDockedInOverlay;
        private bool _navStartupLayout = true;
        private bool _navCollapsed;
        private bool? _manualNavCollapsed;
        private bool _rdpNavigationOpen;
        private bool _refreshingRdpSettingsUsers;
        private const double NavCompactWidth = 70;
        private const double NavExpandedWidth = 203;
        private const double NavCompactBreakpoint = 1050;

        public MainWindow()
        {
            InitializeComponent();
            // The first ICO frame is the small taskbar glyph. Use the full artwork on high-DPI screens.
            if (DesktopAppMark.Source is System.Windows.Media.Imaging.BitmapFrame { Decoder: { Frames.Count: > 0 } icons })
                DesktopAppMark.Source = icons.Frames.MaxBy(frame => frame.PixelWidth);
            MoonArt.Float(SidebarFoot);
            Backdrop.AttachMotion(BackdropMotion, MoonSpark);
            SidebarViewport.SizeChanged += (_, _) => UpdateSidebarFoot();
            RailIcons.SizeChanged += (_, _) => UpdateSidebarFoot();
            PageHost.SizeChanged += (_, _) => QueueGlassClip();
            PageHost.AddHandler(Expander.ExpandedEvent, new RoutedEventHandler((_, _) => QueueGlassClip()), true);
            PageHost.AddHandler(Expander.CollapsedEvent, new RoutedEventHandler((_, _) => QueueGlassClip()), true);
            PageHost.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnGlassScrollChanged), true);
            PageHost.AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) =>
            {
                if (e.OriginalSource is TabControl { IsVisible: true, SelectedContent: UIElement content })
                    RevealSection(content);
            }), true);
            Loaded += (_, _) => RefreshGlassAppearance();
            PreviewMouseMove += (_, e) =>
            {
                if (AllowGlassMotion && IsActive)
                {
                    Backdrop.WakeMotion();
                    GlassResponseLayer.Follow(e.GetPosition(GlassResponseLayer));
                }
            };
            PreviewMouseLeftButtonUp += (_, _) => GlassResponseLayer.Release();
            Deactivated += (_, _) => GlassResponseLayer.Clear();
            InitializeSidebarSubmenus();
            ApplyMainPageCardTheme();
            UpdateNavSurfaceShape(collapsed: false);

            // ── ★ 必须是非分层窗口 ──
            // 实测：AllowsTransparency=True 的分层窗口里，RDP ActiveX 控件能连上、
            // 会话也是 Active，但**画面永远全黑**（WPF 空域限制在分层窗口下的表现）。
            // 所以这里默认不开透明，改用不透明的深色底 + 圆角裁剪。
            ApplyOpaqueMode();

            _pages["overview"] = PageOverview;
            _pages["launch"] = PageLaunch;
            _pages["console"] = PageConsole;
            _pages["rdp-settings"] = PageRdpSettings;
            RdpSettingsHost.Content = ConsoleView.DetachGeneralSettingsForSidebar();
            RdpAccountHost.Content = ConsoleView.DetachAccountEditor();
            _pages["update"] = PageUpdate;
            _pages["routeupdate"] = PageRouteUpdate;
            _pages[BgiJsPageKey] = BgiJsRepositoryHost;
            DesktopPlugins.Changed += RefreshRoutePage;
            RouteRepository.Changed += RefreshRouteUploadEntry;
            DesktopPlugins.Changed += RefreshBgiJsPage;
            DesktopPlugins.Changed += RefreshMiyousheModules;
            DesktopPlugins.Changed += RefreshOpenSidebarSubmenu;
            ModuleLayoutSettings.Changed += RefreshModuleNavigation;
            Closed += (_, _) =>
            {
                DesktopPlugins.Changed -= RefreshRoutePage;
                RouteRepository.Changed -= RefreshRouteUploadEntry;
                DesktopPlugins.Changed -= RefreshBgiJsPage;
                DesktopPlugins.Changed -= RefreshMiyousheModules;
                DesktopPlugins.Changed -= RefreshOpenSidebarSubmenu;
                CloseSidebarSubmenu();
                ModuleLayoutSettings.Changed -= RefreshModuleNavigation;
                ConfigStore.ConfigurationChanged -= OnRdpSettingsConfigurationChanged;
                if (PageMiyoushe.Children.Count != 0) MiyousheModuleView.OnPageDeactivated();
                if (PageMessages.Children.Count != 0) MessageCenterView.SetActive(false);
                DetachTrustModule();
                GroupPage.ClearGroup();
                if (RouteRepositoryHost.Content is RouteRepositoryPage routePage) routePage.SetActive(false);
                SetLocalRouteViewActive(false);
                RouteUpdateHost.Content = null;
                _localRouteModule = null;
                DetachBgiJsPage();
            };
            RefreshRoutePage();
            RefreshBgiJsPage();
            _pages["datacenter"] = PageDataCenter;
            _pages[TrustPageKey] = PageSessionTrustRoot;
            _pages["remote"] = PageRemote;
            _pages["sessions"] = PageSessions;
            _pages["tools"] = MoreToolsView;
            _pages["procs"] = PageProcs;
            _pages["cli"] = PageCli;
            _pages["miyoushe"] = PageMiyoushe;
            _pages["messages"] = PageMessages;
            _pages[GroupPageKey] = GroupPage;
            _pages["plugins"] = PagePluginRepository;
            _pages["feedback"] = PageFeedback;
            _pages["settings"] = PageSettings;
            RefreshMiyousheModules();

            var state = ConfigStore.LoadState();
            RestoreWindowSize(state);

            SourceInitialized += (_, __) =>
            {
                ApplyDwmCorners();
                HookMaximizeWorkArea();
            };

            Loaded += (_, __) => FitRestoredWindowToWorkArea();
            Loaded += MainWindow_Loaded;
            ShowVersion();
            RemoteLink.Changed += UpdateRemoteTitleAccount;
            Closed += (_, __) => RemoteLink.Changed -= UpdateRemoteTitleAccount;
            UpdateRemoteTitleAccount();

            _activeUpdateEndpoint = CloudUpdater.ConfiguredUpdateEndpoint;
            _activeExperimentalUpdates = CloudUpdater.IncludesExperimentalUpdates;
            CloudUpdater.ReleaseAnnounced += OnReleaseAnnounced;
            RemoteLink.UpdateEndpointChanged += OnUpdateEndpointChanged;
            DesktopPlugins.Changed += OnUpdateEndpointChanged;
            Closed += (_, __) =>
            {
                CloudUpdater.ReleaseAnnounced -= OnReleaseAnnounced;
                RemoteLink.UpdateEndpointChanged -= OnUpdateEndpointChanged;
                DesktopPlugins.Changed -= OnUpdateEndpointChanged;
                _updateCheck?.Lifetime.Cancel();
                PluginRepositoryView.OnPageDeactivated();
            };
            if (App.LoginSequence == null) SilentUpdateCheck();
            // ★ 非默认身份（如挂机验证版 SoulLink-Stable.exe）在标题上加标识，
            //   避免两个窗口标题完全相同、分不清哪个是哪个。
            try
            {
                if (CloudUpdater.IsDevelopmentBuild)
                {
                    Title = "SoulLink - DEV (do not use)";
                    // ★ t59：开发版的徽章必须写 "DEV"，不能沿用 "挂机版" ——
                    //   否则窗口里仍然显示「SoulLink [挂机版] v3.3.49」，
                    //   用户会以为这是挂机版被换成了新版本（实际是开发版）。
                    if (IdentityBadge != null) { IdentityBadge.Visibility = Visibility.Visible; }
                    if (IdentityBadgeText != null) IdentityBadgeText.Text = "DEV";
                }
                else if (!string.Equals(AppIdentity.Name, "SoulLink", StringComparison.OrdinalIgnoreCase))
                {
                    Title = "SoulLink · 挂机验证版";
                    // 左上角同时挂可见标识 —— 标题栏文字在最大化时容易被忽略，
                    // 而两个程序的操作按钮几乎一样，靠这个一眼区分。
                    if (IdentityBadge != null) IdentityBadge.Visibility = Visibility.Visible;
                }
            }
            catch { }
            ThemeManager.AppearanceChanged += RefreshWorkbenchAppearance;
            Closed += (_, _) =>
            {
                ThemeManager.AppearanceChanged -= RefreshWorkbenchAppearance;
                if (_activePage == "datacenter") DataCenterView.OnPageDeactivated();
            };
            Loaded += (_, __) => ThemeManager.Apply();
            Closing += MainWindow_Closing;
            StateChanged += (_, __) => { UpdateMaxGlyph(); SyncUiVisible(); };
            // ★ 最小化到托盘走的是 Hide()，它**不触发 StateChanged**，
            //   必须单独监听 IsVisibleChanged，否则"隐藏后还在重绘"的 bug 又回来了。
            IsVisibleChanged += (_, __) => SyncUiVisible();
            Activated += (_, _) => SyncSelectedDisplay();
            Deactivated += (_, _) => SyncSelectedDisplay();
            Closed += (_, _) =>
            {
                _displaySync?.Abort();
                SetSelectedDisplay(DesktopDisplay.Hidden);
                _displayReady = false;
            };

            SelfSessionText.Text = "Session " + SessionService.CurrentSessionId;
            SelfUserText.Text = SessionService.CurrentUser;

            SettingsView.DeliveryStatusChanged += OnDeliveryStatusChanged;
            // ★ 2026-11-24 修「引擎状态只查一次」：投送失败/手动重试随时触发重查（订阅一次，全局静态事件）
            Services.AgentSync.RecheckRequested += OnEngineRecheck;
            Closed += (_, _) =>
            {
                Services.AgentSync.RecheckRequested -= OnEngineRecheck;
                _engineRecheckTimer?.Dispose();
            };
            LaunchView.MainWindowRef = this;


            // 联机大厅是独立页面，不再回连会话相关的动作。
            // （原来的在线会话页已被 LobbyPage 取代）
            ConsoleView.MainWindowRef = this;
            Closed += (_, _) => ConsoleView.OnMainWindowClosed();
            ConsoleView.ViewPage.IsVisibleChanged += (_, e) =>
            {
                Backdrop.SetRemoteViewVisible((bool)e.NewValue);
                Dispatcher.InvokeAsync(RefreshResponsiveNavigation, DispatcherPriority.Loaded);
            };
            SideNavHost.SizeChanged += (_, _) => RefreshResponsiveNavigation();
            Backdrop.SetRemoteViewVisible(ConsoleView.ViewPage.IsVisible);
            ConsoleView.AddRequested += () => NavigateTo("sessions");

            // ★ 3.3.49：自动化「会话操作」执行器桥接 —— 由控制台页真正掌握 RDP 控件。
            Services.FlowRunner.SessionOpBridge =
                (user, kind, wait) => ConsoleView.RunSessionOpAsync(user, kind, wait);
            Services.FlowRunner.AuthorizedSessionOpBridge = ConsoleView.RunAutomationSessionOpAsync;
            ModuleMessaging.RestoreSessionAgent = ConsoleView.RestoreSessionAgentAsync;
            ModuleMessaging.SessionOperation = (id, user, start, authorize, logoffStamp) => ConsoleView.RunSessionOpAsync(user,
                start ? FlowRunner.SessionOpKind.Login : FlowRunner.SessionOpKind.Logoff, 0, id, authorize, logoffStamp);
            ModuleMessaging.ScheduledSessionLogin = ConsoleView.RequestScheduledSessionLoginAsync;
            ModuleMessaging.SessionRestart = (id, user, authorize, logoffStamp) =>
                ConsoleView.RestartSessionAsync(user, id, authorize, logoffStamp);

            UpdateMaxGlyph();
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, __) =>
            {
                if (App.Config.Settings.ThemeMode == 0)
                    Dispatcher.Invoke(ThemeManager.Apply);

                // 强调色会随用户换主题/换壁纸变化，重新取一次，不用等下次激活。
                try { Dispatcher.BeginInvoke(new Action(UpdateBorderColor)); } catch { }
            };

            _navStartupLayout = false;
            RefreshResponsiveNavigation();
            UpdateRailHighlight();
            _automationScheduler = new AutomationScheduler();
            _initialized = true;

            if (!string.IsNullOrEmpty(App.StartupPage)) SelectPage(App.StartupPage);
        }

        private void UpdateRemoteTitleAccount()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(UpdateRemoteTitleAccount);
                return;
            }

            var state = RemoteLink.GetAccountDisplayState(out var badge);
            RemoteTitleAccount.Visibility = state.SignedIn ? Visibility.Visible : Visibility.Collapsed;
            RemoteTitleUsername.Text = state.SignedIn ? state.Username : "";
            RemoteTitleUsername.ToolTip = state.SignedIn ? state.Username : null;
            RemoteTitleAccount.ToolTip = state.UpgradeMessage.Length > 0 ? state.UpgradeMessage : null;
            RemoteTitleVipText.Text = badge.Text;
            RemoteTitleVipText.SetResourceReference(TextBlock.ForegroundProperty, state.Vip ? "AmberBrush" : "TextMuted");
            RemoteTitleVipBadge.SetResourceReference(Border.BorderBrushProperty, state.Vip ? "AmberBrush" : "StrokeMid");
            string membership = badge.Description;
            RemoteTitleVipBadge.ToolTip = membership;
            System.Windows.Automation.AutomationProperties.SetName(RemoteTitleVipBadge, membership);
            PluginRepositoryView.OnAccountChanged(state.Endpoint, state.Username);
        }

        internal void ApplyMainPageCardTheme()
        {
            RefreshSceneBanner();
            PreviewCardTransparency();
            _mainPageCards.ApplyTheme(PageHost.Resources);
        }

        internal void PreviewCardTransparency() => _mainPageCards.PreviewTransparency(App.Config.Settings.DesktopLightweight ? 0 : App.Config.Settings.CardTransparency);

        /// <summary>
        /// 用 DWM 给窗口做系统级圆角（Windows 11）。
        /// 非分层窗口下这是唯一能得到真圆角的方式。
        /// </summary>
        private void ApplyDwmCorners()
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                bool ok = SoulLink.Services.WindowCorners.ApplyRounded(hwnd);
                UpdateBorderColor();
                App.Breadcrumb("DWM 圆角: " + (ok ? "已应用" : "不支持（Win10 或更早）"));
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("MainWindow.ApplyDwmCorners", ex);
            }
        }

        // ═══ RDP 控制台全屏：chrome 收纳 ═══════════════════════════════════
        //
        // 全屏的真源状态在 ConsolePage._isFullScreen；这里只负责把窗口自身的
        // chrome（标题栏 / 侧栏 / 内边距）收起来或还原。窗口几何、Topmost、
        // DWM 圆角由 ConsolePage 在同一拍里设置（它要做显示器矩形协商）。

        private Thickness _fsChromeMargin;
        private GridLength _fsTitleHeight;
        private GridLength _fsNavWidth;
        private Thickness _fsPageMargin;
        private Visibility _fsNavRailVisibility;
        private bool _chromeFullscreen;

        /// <summary>是否处于全屏 chrome 收纳状态。</summary>
        public bool IsChromeFullscreen => _chromeFullscreen;

        /// <summary>全屏时收纳窗口标题和侧栏，退出时恢复响应式布局。</summary>
        public void SetChromeFullscreen(bool on)
        {
            if (on)
            {
                if (_chromeFullscreen) return;
                RememberNormalWindowSize();
                _chromeFullscreen = true;

                _fsChromeMargin = ChromeGrid.Margin;
                _fsTitleHeight = TitleRow.Height;
                _fsNavWidth = NavColumn.Width;
                _fsPageMargin = PageHost.Margin;
                _fsNavRailVisibility = NavRail.Visibility;
                _rdpNavigationOpen = false;
                CloseSidebarSubmenu();
                RestoreNavRail();

                ChromeGrid.Margin = new Thickness(0);
                TitleRow.Height = new GridLength(0);
                PageHost.Margin = new Thickness(0);
                NavColumn.Width = new GridLength(0);
                NavRail.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (!_chromeFullscreen) return;
                _chromeFullscreen = false;

                ChromeGrid.Margin = _fsChromeMargin;
                TitleRow.Height = _fsTitleHeight;
                PageHost.Margin = _fsPageMargin;
                NavColumn.Width = _fsNavWidth;
                NavRail.Visibility = _fsNavRailVisibility;

                RefreshResponsiveNavigation();
            }
        }

        /// <summary>
        /// 边框固定使用系统主题强调色；只在创建窗口、系统强调色变化时设置。
        ///
        /// 不要在每次激活/失活时切换 DWMWA_BORDER_COLOR（尤其不要切到
        /// DWMWA_COLOR_NONE）：窗口切换焦点会反复重设非客户区，产生可见闪框。
        ///
        /// ★ 关键修复（边框没有用上系统强调色）：
        ///   DWMWA_BORDER_COLOR 要的是 COLORREF（0x00BBGGRR，alpha 必须是 0x00）。
        ///   旧代码直接把 0xFFRRGGBB 的 ARGB 传进去，DWM 一律返回 E_INVALIDARG，
        ///   边框从来没被改过色 —— 于是永远显示系统默认边框。
        ///   颜色换算与校验都在 WindowCorners.SetBorderColor 里完成。
        ///
        /// 焦点变化不再调用这里，避免自定义窗口随激活状态反复重设 DWM 属性。
        /// </summary>
        /// <summary>供外部（如档位切换）主动刷新窗口边框色。</summary>
        public static void RefreshWindowBorder()
        {
            try
            {
                if (Application.Current?.MainWindow is MainWindow mw)
                    mw.Dispatcher.BeginInvoke(new Action(mw.UpdateBorderColor));
            }
            catch { }
        }

        private void UpdateBorderColor()
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;

                uint accent = SoulLink.Services.WindowCorners.GetSystemAccentColor();
                bool ok = SoulLink.Services.WindowCorners.SetBorderColor(hwnd, accent);
                App.Breadcrumb("边框色 固定系统强调色 accent=#" + (accent & 0xFFFFFF).ToString("X6") + " ok=" + ok);
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("MainWindow.UpdateBorderColor", ex);
            }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            InputTrace.Write("MAIN_ACT", "主窗口激活 IsVisible=" + IsVisible + " state=" + WindowState);
            // 不再随焦点切换修改 DWM 边框属性。
        }

        /// <summary>★ 临时诊断：记录每一次 WindowState 变化，定位"装完服务后按 X 主窗口消失"。</summary>
        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            InputTrace.Write("MAIN_STATE", "主窗口状态=" + WindowState + " IsVisible=" + IsVisible
                + " Active=" + IsActive + " 调用方=" + InputTrace.Caller(4));
        }

        protected override void OnDeactivated(EventArgs e)
        {
            base.OnDeactivated(e);
            CloseSidebarSubmenu();
            InputTrace.Write("MAIN_DEACT", "主窗口失活 IsVisible=" + IsVisible
                + " state=" + WindowState + " 调用方=" + InputTrace.Caller(3));
            CloseRdpNavigation();
            _navOverlayWindow?.HideForOwnerState();
            // 不再随焦点切换修改 DWM 边框属性。
        }



        private void HookMaximizeWorkArea()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var source = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
            source?.AddHook(ResizeBorderHook);
            source?.AddHook(MaximizeWorkAreaHook);
            source?.AddHook(WindowSizingHook);
        }

        private const int WM_GETMINMAXINFO = 0x0024;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_SETCURSOR = 0x0020;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);

        private IntPtr ResizeBorderHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_NCHITTEST && WindowState == WindowState.Normal && ResizeMode == ResizeMode.CanResize)
                return WindowResizeHit.Test(this, lParam, CursorClip.Clip, ref handled);

            if (msg == WM_SETCURSOR && WindowState == WindowState.Normal && ResizeMode == ResizeMode.CanResize)
            {
                int hit = (int)lParam & 0xFFFF;
                int cursor = hit is 10 or 11 ? 32644 : hit is 12 or 15 ? 32645
                    : hit is 13 or 17 ? 32642 : hit is 14 or 16 ? 32643 : 0;
                if (cursor != 0)
                {
                    SetCursor(LoadCursor(IntPtr.Zero, new IntPtr(cursor)));
                    handled = true;
                    return new IntPtr(1);
                }
            }
            return IntPtr.Zero;
        }

        private struct NativePoint { public int X, Y; }
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        private struct MinMaxInfo
        {
            public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
        }
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Monitor, WorkArea;
            public int Flags;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        private IntPtr MaximizeWorkAreaHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
            var monitor = MonitorFromWindow(hwnd, 2);
            var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;

            var mmi = (MinMaxInfo)System.Runtime.InteropServices.Marshal.PtrToStructure(
                lParam, typeof(MinMaxInfo));
            var work = info.WorkArea;
            var monitorBounds = info.Monitor;
            mmi.MaxPosition.X = work.Left - monitorBounds.Left;
            mmi.MaxPosition.Y = work.Top - monitorBounds.Top;
            mmi.MaxSize.X = work.Right - work.Left;
            mmi.MaxSize.Y = work.Bottom - work.Top;

            // MinWidth/MinHeight 是 DIP；原生拖动边界必须使用当前显示器的物理像素。
            // 否则 WM_GETMINMAXINFO 被标记为已处理后，窗口仍可能缩得比布局下限更小，
            // 导致标题栏被裁掉、RDP 原生画面越界，边框也无法再拖大恢复。
            var dpi = VisualTreeHelper.GetDpi(this);
            mmi.MinTrackSize.X = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
            mmi.MinTrackSize.Y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);

            System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, false);
            handled = true;
            return IntPtr.Zero;
        }

        /// 关闭分层窗口。RDP 画面必须跑在非分层窗口里，否则全黑。
        /// 视觉上用「深色底 + 圆角 + 自绘边框」替代原来的透明发光层。
        /// </summary>
        private void ApplyOpaqueMode()
        {
            try
            {
                AllowsTransparency = false;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.CanResize;

                SetResourceReference(BackgroundProperty, "WindowBackground");

                // 圆角仍交给 DWM；缩放、客户区与最大化使用 WPF 自带的 WindowChrome。
                // 不再另行拦截 WM_NCCALCSIZE / WM_NCHITTEST，避免两套几何互相覆盖。
                WindowChrome.SetWindowChrome(this, new WindowChrome
                {
                    CaptionHeight = 0,
                    ResizeBorderThickness = new Thickness(6),
                    GlassFrameThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0),
                    UseAeroCaptionButtons = false
                });
                WindowChrome.SetIsHitTestVisibleInChrome(this, true);

                // 窗口底色 + DWM 圆角。
                // ★ 内容区必须留出边距，否则方形内容会铺到 DWM 圆角之外，
                //   在窗口边缘露出一圈残留的浅色边（用户反馈：
                //   「以中/低画质启动会有一圈灰框，切到高画质就消失」）。
                //
                //   这里原来写的是 Thickness(0) —— 与上面这条注释自相矛盾，
                //   也解释了为什么只有低档位才看得见：
                //   高档位有 AuroraBackdrop 每帧全量重绘，把那圈残余盖住了；
                //   关掉动画后底层不再重绘，露出的窗口底色就暴露出来。
                //
                //   现在与 ToggleMax() 保持同一套边距规则，启动路径不再漏设。
                RootLayer.Effect = null;
                // ★★ 回到 0：不要把内容内缩。★★
                //
                //   DWM 圆角裁的是**窗口**四角，WPF 内容铺满客户区即可跟随；
                //   一旦给 RootLayer 留 Margin，那圈露出的就是窗口 Background，
                //   在深色主题下表现为窗口内侧一圈浅色细边
                //   （用户反馈：「高画质没事，中低画质启动就有一圈灰框」）。
                //
                //   之前误以为是"内容顶到圆角外"，实际恰恰相反：
                //   内缩才会露边。ToggleMax 里的 2/14 同理已一并移除。
                RootLayer.Margin = new Thickness(0);

                // 关键：不给 Shell 铺满整个窗口，让 DWM 的圆角能被看到
                Shell.CornerRadius = new CornerRadius(0);
                Shell.BorderThickness = new Thickness(0);
                Shell.SetResourceReference(BackgroundProperty, "WindowBackground");
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("MainWindow.ApplyOpaqueMode", ex);
            }
        }

        /// <summary>按名字切页（启动参数 --page 用）。</summary>
        public void SelectPage(string tag)
        {
            NavigateTo(tag);
        }


        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (App.IsNativeStartupQaFixture)
            {
                _offlineStartupConsole?.QueueNativeStartupFromMainWindow();
                return;
            }
            App.Breadcrumb("MainWindow.Loaded");
            if (!ThemeManager.AnimationsDisabled)
                TryBeginStoryboard(FindResource("FadeIn") as Storyboard);

            if (Application.Current is not App { RdpCommandHost: true }) StartWindowServices();
            if (!_startupPageApplied) SetActivePage("overview");
        }

        private bool _windowServicesStarted;

        internal void StartWindowServices()
        {
            if (_windowServicesStarted) return;
            _windowServicesStarted = true;
            if (App.StartupRdp.PausedForDevUpdate && App.Config.Settings.AutoConnectAccountIds is { Count: > 0 })
            {
                const string notice = "DEV 更新后，本次启动已暂停 RDP 自动连接。可手动连接，下次正常启动时恢复原设置。";
                LogBus.Info(notice);
                Title += " · 本次启动已暂停 RDP 自动连接";
                IdentityBadge.ToolTip = notice;
            }
            if (App.LoginSequence is { Waiting: true } login) _ = PrepareLoginAsync(login);
            else ConsoleView.QueueNativeStartupFromMainWindow();
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                await EnsureEngineAsync().ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() => LaunchView.RefreshSessions());
            });
        }

        private bool _startupPageApplied;


        /// <summary>标题栏副标题显示版本号（从程序集读取，升版本后自动跟随）。</summary>
        private void ShowVersion()
        {
            try
            {
                if (VersionText == null) return;
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                var ver = asm.GetName().Version;
                // ★ 单文件发布时 asm.Location 为空，不能直接用 FileVersionInfo。
                //   优先读 InformationalVersion（csproj 的 <Version>），退回程序集版本。
                string? info = null;
                try
                {
                    var attrs = asm.GetCustomAttributes(
                        typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
                    if (attrs != null && attrs.Length > 0)
                        info = ((System.Reflection.AssemblyInformationalVersionAttribute)attrs[0])
                                   .InformationalVersion;
                }
                catch { }
                string text;
                if (!string.IsNullOrWhiteSpace(info))
                {
                    int plus = info!.IndexOf('+');      // 去掉 SourceRevisionId 后缀
                    if (plus > 0) info = info.Substring(0, plus);
                    text = "v" + TrimRevision(info);
                }
                else text = "v" + TrimRevision(ver?.ToString() ?? "1.0.0");
                VersionText.Text = text;
                VersionText.ToolTip = text + " · 点击检查更新";
            }
            catch { if (VersionText != null) VersionText.Text = "v1.0.0"; }
        }

        // ── 云端更新 ────────────────────────────────────────────────
        // 并行的主动检查和发布通知共用一条清单请求。
        private sealed record PendingUpdateCheck(Uri? Endpoint, bool IncludeExperimental, CancellationTokenSource Lifetime,
            Task<CloudUpdater.Manifest?> Result);

        private PendingUpdateCheck? _updateCheck;
        private ReleaseNotesWindow? _updateWindow;
        private Uri? _activeUpdateEndpoint;
        private bool _activeExperimentalUpdates;
        private bool _updateChecked;
        private CloudUpdater.Manifest? _checkedRelease;
        private readonly HashSet<string> _notifiedUpdateVersions = new(StringComparer.Ordinal);

        private async void SilentUpdateCheck()
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6));
                if (IsLoaded && !_updateChecked) await CheckUpdateQuietAsync();
            }
            catch { }
        }

        private async Task CheckUpdateQuietAsync()
        {
            try { await CheckUpdateAsync(); }
            catch { /* 静默检查失败不提示 */ }
        }

        private void ShowCheckedRelease(CloudUpdater.Manifest? release)
        {
            _updateChecked = true;
            _checkedRelease = release;
            string? available = release != null && CloudUpdater.IsNewer(release) ? release.Version : null;
            ApplyUpdateBadge(available);
            if (available != null && _notifiedUpdateVersions.Add(available) && Application.Current is App app)
                app.NotifyWindowsUpdate(available);
        }

        private async Task<CloudUpdater.Manifest?> CheckUpdateAsync()
        {
            var endpoint = CloudUpdater.ConfiguredUpdateEndpoint;
            var includeExperimental = CloudUpdater.IncludesExperimentalUpdates;
            if (_updateCheck == null || _updateCheck.Endpoint != endpoint || _updateCheck.IncludeExperimental != includeExperimental)
            {
                _updateCheck?.Lifetime.Cancel();
                var lifetime = new CancellationTokenSource();
                _updateCheck = new PendingUpdateCheck(endpoint, includeExperimental, lifetime,
                    CloudUpdater.FetchLatestReleaseAsync(endpoint, includeExperimental, lifetime.Token));
            }
            var check = _updateCheck;
            try
            {
                var release = await check.Result;
                if (endpoint != CloudUpdater.ConfiguredUpdateEndpoint ||
                    includeExperimental != CloudUpdater.IncludesExperimentalUpdates) return null;
                if (ReferenceEquals(_updateCheck, check)) ShowCheckedRelease(release);
                return release;
            }
            finally
            {
                if (ReferenceEquals(_updateCheck, check)) _updateCheck = null;
                check.Lifetime.Dispose();
            }
        }

        private void OnUpdateEndpointChanged()
        {
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                var source = CloudUpdater.ConfiguredUpdateEndpoint;
                var includeExperimental = CloudUpdater.IncludesExperimentalUpdates;
                if (_activeUpdateEndpoint == source && _activeExperimentalUpdates == includeExperimental) return;
                _activeUpdateEndpoint = source;
                _activeExperimentalUpdates = includeExperimental;
                _updateChecked = false;
                _checkedRelease = null;
                _updateCheck?.Lifetime.Cancel();
                _updateCheck = null;
                ApplyUpdateBadge(null);
                _ = CheckUpdateQuietAsync();
            }));
        }

        private void OnReleaseAnnounced(Uri endpoint, Version version)
        {
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.BeginInvoke(new Action(() => _ = VerifyAnnouncedReleaseAsync(endpoint, version)));
        }

        private async Task VerifyAnnouncedReleaseAsync(Uri endpoint, Version version)
        {
            if (endpoint != CloudUpdater.ConfiguredUpdateEndpoint || version.Build > 0 && !CloudUpdater.IncludesExperimentalUpdates ||
                HasVerifiedAnnouncement(_checkedRelease, endpoint, version)) return;
            try
            {
                bool joinedExistingCheck = _updateCheck?.Endpoint == endpoint;
                var result = await CheckUpdateAsync();
                if (joinedExistingCheck && endpoint == CloudUpdater.ConfiguredUpdateEndpoint &&
                    !HasVerifiedAnnouncement(result, endpoint, version))
                    await CheckUpdateAsync();
            }
            catch { }
        }

        private static bool HasVerifiedAnnouncement(CloudUpdater.Manifest? release, Uri endpoint, Version version)
            => release != null && release.UpdateEndpoint == endpoint &&
                CloudUpdater.IsEligible(release, CloudUpdater.IncludesExperimentalUpdates) && Version.Parse(release.Version) >= version;

        /// <summary>把版本号标记为「有更新」。不暴露任何发布地址。</summary>
        private void ApplyUpdateBadge(string? version)
        {
            try
            {
                if (VersionText == null) return;
                if (version != null)
                {
                    VersionText.SetResourceReference(TextBlock.ForegroundProperty, "AmberBrush");
                    VersionButton.ToolTip = VersionText.ToolTip = "发现新版本 v" + version + "，点击查看";
                    if (UpdateDot != null) UpdateDot.Visibility = Visibility.Visible;

                    // ★ 3.2.3：用文字明确告诉用户"有新版本"，不再只靠一个圆点。
                    if (UpdateHintText != null)
                    {
                        UpdateHintText.Text = "有新版本 v" + version;
                        UpdateHintText.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    VersionText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
                    VersionButton.ToolTip = VersionText.ToolTip = "点击检查更新";
                    if (UpdateDot != null) UpdateDot.Visibility = Visibility.Collapsed;
                    if (UpdateHintText != null) UpdateHintText.Visibility = Visibility.Collapsed;
                }
            }
            catch { }
        }

        private void VersionText_Click(object sender, RoutedEventArgs e)
        {
            if (_updateWindow != null)
            {
                _updateWindow.Activate();
                return;
            }

            bool started;
            _updateWindow = new ReleaseNotesWindow(CheckUpdateAsync) { Owner = this };
            try { started = _updateWindow.ShowDialog() == true; }
            finally { _updateWindow = null; }
            if (!started) return;

            // 更新器等待主程序退出后替换文件。
            if (Application.Current is App app) app.ExitApp();
        }

        private static string TrimRevision(string version)
        {
            var parts = (version ?? "").Split('.');
            if (parts.Length >= 3) return parts[0] + "." + parts[1] + "." + parts[2];
            return version;
        }

        /// <summary>
        /// ★ 2026-11-24：AgentSync 主动请求重查（投送失败 / 手动重试 / 周期性检测）。
        ///   补登记时该方法体只被订阅、定义缺失导致编译失败（CS0103），此处补齐最小实现：
        ///   回到 UI 线程重新 Inspect 并渲染，不阻塞调用方。
        /// </summary>
        private void OnEngineRecheck(string reason) => _ = RefreshEngineAsync(invalidate: true);

        private void RenderEngine(AgentDeliveryMode mode, AgentDeliveryStatus status, bool settling = false)
        {
            Volatile.Write(ref _engineDisplayedMode, (int)mode);
            var (resource, title) = settling ? ("TextMuted", "正在检测投送方式") : status.Presentation(mode);
            UiBrush.BindColor(EngineDot, GlowDot.ColorProperty, resource);
            EngineText.Text = title;
            System.Windows.Automation.AutomationProperties.SetName(EngineBadge, title + "，打开跨会话投送设置");
            string tooltip = string.IsNullOrWhiteSpace(status.Versions)
                ? status.Detail : status.Versions + "\n" + status.Detail;
            EngineBadge.ToolTip = tooltip;
            System.Windows.Automation.AutomationProperties.SetHelpText(EngineBadge, tooltip);
        }

        private void EngineBadge_Click(object sender, RoutedEventArgs e)
        {
            NavigateTo("settings");
            SettingsView.ShowGeneralSettings(scrollToDelivery: true);
        }

        private IDisposable? _engineRecheckTimer;
        private AgentDeliveryMode? _engineRecheckMode;
        private int _engineDisplayedMode = -1;
        private int _engineCheckInProgress;
        private long _engineCheckRevision;
        private DateTime _engineRetryAfterUtc;
        private string _engineUpdateNote = "";

        private void UpdateEngineRecheck(AgentDeliveryMode mode)
        {
            if (_engineRecheckMode == mode && _engineRecheckTimer != null) return;
            _engineRecheckTimer?.Dispose();
            _engineRecheckMode = mode;
            int seconds = mode == AgentDeliveryMode.WindowsService ? 30 : 5;
            _engineRecheckTimer = TickHub.RegisterBackground("EnginePeriodicRecheck", seconds, () => _ = RefreshEngineAsync());
        }

        private void OnDeliveryStatusChanged(AgentDeliveryMode mode, AgentDeliveryStatus status)
        {
            Interlocked.Increment(ref _engineCheckRevision);
            UpdateEngineRecheck(mode);
            RenderEngine(mode, status);
        }

        private async Task EnsureEngineAsync()
        {
            await Dispatcher.InvokeAsync(() => UpdateEngineRecheck(App.Config.Settings.DeliveryMode));
            await RefreshEngineAsync().ConfigureAwait(false);
        }

        private async Task RefreshEngineAsync(bool invalidate = false)
        {
            if (Dispatcher.HasShutdownStarted) return;
            if (invalidate) Interlocked.Increment(ref _engineCheckRevision);
            if (Interlocked.CompareExchange(ref _engineCheckInProgress, 1, 0) != 0) return;
            long revision = Volatile.Read(ref _engineCheckRevision);
            var mode = App.Config.Settings.DeliveryMode;
            try
            {
                if (Volatile.Read(ref _engineDisplayedMode) != (int)mode)
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (Volatile.Read(ref _engineDisplayedMode) != (int)mode)
                            ShowCurrentMode(new(EngineState.Error, "正在检测当前投送方式。", ""), settling: true);
                    });
                var status = await Task.Run(() => AgentDeliveryStatus.Inspect(mode)).ConfigureAwait(false);
                if (mode == AgentDeliveryMode.WindowsService && App.Config.Settings.DeliveryMode == mode)
                {
                    bool needsUpdate = AgentSync.RequiresUpdate(status.State);
                    if (!needsUpdate && status.State != EngineState.NotRunning) _engineUpdateNote = "";
                    else if (!App.SkipAutomaticEngineSync && SystemLauncher.IsElevated &&
                        !AgentSync.InstallingComponents && DateTime.UtcNow >= _engineRetryAfterUtc)
                    {
                        bool ok = true;
                        if (needsUpdate)
                        {
                            await Dispatcher.InvokeAsync(() => ShowCurrentMode(status with { Detail = "正在更新引擎组件…" }));
                            if (App.Config.Settings.DeliveryMode != mode) return;
                            (ok, _engineUpdateNote) = await AgentSync.RepairAsync(allowElevation: false).ConfigureAwait(false);
                            status = await Task.Run(() => AgentDeliveryStatus.Inspect(mode)).ConfigureAwait(false);
                        }
                        if (ok && status.State == EngineState.NotRunning && App.Config.Settings.DeliveryMode == mode)
                        {
                            await Dispatcher.InvokeAsync(() => ShowCurrentMode(status with { Detail = "正在启动 Windows 服务…" }));
                            if (App.Config.Settings.DeliveryMode != mode) return;
                            var (started, message) = await AgentSync.StartInstalledBrokerAsync().ConfigureAwait(false);
                            if (!started && _engineUpdateNote != message) LogBus.Warn("启动 Windows 服务失败", message);
                            (ok, _engineUpdateNote) = (started, message);
                            status = await Task.Run(() => AgentDeliveryStatus.Inspect(mode)).ConfigureAwait(false);
                        }
                        _engineRetryAfterUtc = ok ? DateTime.MinValue : DateTime.UtcNow.AddMinutes(2);
                    }
                    if (_engineUpdateNote.Length > 0)
                        status = status with { Detail = status.Detail + "\n" + _engineUpdateNote };
                }
                await Dispatcher.InvokeAsync(() => ShowCurrentMode(status));
            }
            catch (Exception error)
            {
                App.AppendErrorLog("RefreshEngine", error);
                if (!Dispatcher.HasShutdownStarted)
                    await Dispatcher.InvokeAsync(() => ShowCurrentMode(new(EngineState.Error, "无法检测跨会话投送。请从设置重新检测。", "")));
            }
            finally
            {
                Interlocked.Exchange(ref _engineCheckInProgress, 0);
                if (revision != Volatile.Read(ref _engineCheckRevision)) _ = RefreshEngineAsync();
            }

            void ShowCurrentMode(AgentDeliveryStatus result, bool settling = false)
            {
                if (revision != Volatile.Read(ref _engineCheckRevision) || App.Config.Settings.DeliveryMode != mode)
                    return;
                UpdateEngineRecheck(mode);
                RenderEngine(mode, result, settling);
                if (!settling) SettingsView.ApplyBackgroundDeliveryStatus(mode, result);
            }
        }

        private void TryBeginStoryboard(Storyboard? sb)
        {
            try { sb?.Begin(this); } catch { }
        }

        private bool IsRdpViewportVisible => _activePage == "console";

        private void BtnToggleNav_Click(object sender, RoutedEventArgs e)
        {
            if (IsRdpViewportVisible) _rdpNavigationOpen = !_rdpNavigationOpen;
            else _manualNavCollapsed = !_navCollapsed;
            RefreshResponsiveNavigation();
        }

        private void ResetSidebarLayout_Click(object sender, RoutedEventArgs e)
        {
            _manualNavCollapsed = null;
            _rdpNavigationOpen = false;
            RefreshResponsiveNavigation();
        }

        private void RailIcon_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string tag }) return;
            NavigateTo(tag);
            CloseRdpNavigation();
        }

        private void UpdateTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button tab) OpenUpdateTab(tab);
        }

        private void RefreshResponsiveNavigation()
        {
            if (_navStartupLayout || _chromeFullscreen) return;
            bool rdp = IsRdpViewportVisible;
            if (!rdp) _rdpNavigationOpen = false;
            bool useOverlay = rdp && _rdpNavigationOpen;
            double width = SideNavHost.ActualWidth > 0 ? SideNavHost.ActualWidth : Width;
            bool compact = rdp ? !useOverlay : (_manualNavCollapsed ?? width < NavCompactBreakpoint);
            double railWidth = compact ? NavCompactWidth :
                NavExpandedWidth;
            bool shortWindow = SideNavHost.ActualHeight <= 790;
            NavBrandRow.Height = new GridLength(shortWindow ? 50 : 68);
            TitleRow.Height = new GridLength(rdp ? 38 : shortWindow ? 43 : 45);
            double columnWidth = rdp ? 0 : railWidth;
            NavRail.Visibility = !rdp || useOverlay ? Visibility.Visible : Visibility.Collapsed;
            RdpTitleBrand.Visibility = rdp && !useOverlay ? Visibility.Visible : Visibility.Collapsed;
            WorkbenchBrand.Visibility = AppearanceTools.Visibility = rdp || _drawer != null ? Visibility.Collapsed : Visibility.Visible;
            PreviewTools.Visibility = !rdp && _drawer != null ? Visibility.Visible : Visibility.Collapsed;
            RdpShellTools.Visibility = rdp ? Visibility.Visible : Visibility.Collapsed;
            if (rdp && ThemeDrawerHost.Visibility == Visibility.Visible) ToggleThemeDrawer();
            if (rdp && !useOverlay) HighlightRdpLayout(App.Config.Settings.RdpLayoutMode);
            RefreshSceneBanner();

            if (_navCollapsed != compact || _navDockedInOverlay != useOverlay)
            {
                CloseSidebarSubmenu();
                if (useOverlay) EnsureNavOverlayWindow();
                else RestoreNavRail();
                _navCollapsed = compact;
                ApplyNavTextVisibility(compact);
                UpdateNavSurfaceShape(compact);
            }

            if (NavRail.Width != railWidth) NavRail.Width = railWidth;
            if (NavColumn.Width.Value != columnWidth) NavColumn.Width = new GridLength(columnWidth);
            if (useOverlay)
            {
                NavHomeHost.Height = SideNavHost.ActualHeight;
                _navOverlayWindow?.ShowOverlay(railWidth, SideNavHost.ActualHeight);
            }
        }

        private void CloseRdpNavigation()
        {
            if (!_rdpNavigationOpen) return;
            _rdpNavigationOpen = false;
            RefreshResponsiveNavigation();
        }

        private void EnsureNavOverlayWindow()
        {
            if (_navDockedInOverlay) return;
            SideNavHost.Children.Remove(NavRail);
            NavHomeHost.Height = SideNavHost.ActualHeight;
            if (_navOverlayWindow == null)
                _navOverlayWindow = new OwnedOverlayWindow(this, NavHomeHost, NavRail, "展开导航浮层");
            else _navOverlayWindow.Content = NavRail;
            _navDockedInOverlay = true;
        }

        private void RestoreNavRail()
        {
            if (!_navDockedInOverlay) return;
            _navOverlayWindow?.HideOverlay();
            if (_navOverlayWindow != null) _navOverlayWindow.Content = null;
            SideNavHost.Children.Add(NavRail);
            _navDockedInOverlay = false;
        }

        internal void BringNavigationToFront()
        {
            if (_navDockedInOverlay) _navOverlayWindow?.BringToFront();
        }

        internal bool IsNavCollapsedForTheme => _navCollapsed;

        private void ApplyNavTextVisibility(bool compact)
        {
            var visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            foreach (var label in new[]
            {
                NavBrandName, NavTextOverview, NavTextDataCenter, NavTextLaunch, NavTextConsole, NavTextRdpSettings, NavTextRemote,
                NavTextUpdate, NavTextProcs, NavTextSessions, NavTextMiyoushe, NavTextMessages, NavTextCli,
                NavTextPluginRepository, NavTextFeedback, NavTextSettings,
                NavTextMoreTools, NavTextLite, GroupWorkbenchLabel, GroupToolsLabel, GroupManageLabel
            })
                label.Visibility = visibility;
            NavVersionDetails.Visibility = visibility;
            NavCompactVersionIcon.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        }

        // ── 窗口按钮 ──────────────────────────────────────────────────────────

        private void ThemeShortcut_Click(object sender, RoutedEventArgs e)
            => ToggleThemeDrawer();

        private void RdpBatch_Click(object sender, RoutedEventArgs e) => ConsoleView.ChooseConnections();

        private void RdpLayout_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string tag } && int.TryParse(tag, out int mode))
                ConsoleView.SelectLayout(mode);
        }

        internal void HighlightRdpLayout(int mode)
        {
            foreach (var button in RdpLayouts.Children.OfType<RadioButton>())
                button.IsChecked = (string)button.Tag == mode.ToString();
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                ToggleMax();
                return;
            }
            try { DragMove(); } catch { }
        }

        /// <summary>
        /// 把当前窗口的可见性告诉状态中心。
        /// ★ 隐藏时它会停止通知 UI（但仍继续刷新数据，否则挂机自动化会停），
        ///   恢复时先显示已提交的快照，再由后台合并刷新。
        /// </summary>
        private void SyncUiVisible()
        {
            SyncSelectedDisplay();
            try
            {
                bool visible = DesktopPageRefresh.For(this) != DesktopDisplay.Hidden;
                Services.AccountStateCenter.SetUiVisible(visible);
                SyncLobbyVisibility();
                SyncPluginRepositoryVisibility();
            }
            catch { }
        }

        private bool _displayReady;
        private DispatcherOperation? _displaySync;

        private void SyncSelectedDisplay()
        {
            if (!_displayReady || Dispatcher.HasShutdownStarted) return;
            var display = DesktopPageRefresh.For(this);
            if (display == DesktopDisplay.Hidden)
            {
                _displaySync?.Abort();
                _displaySync = null;
                SetSelectedDisplay(display);
                return;
            }
            // Restore, Show and Activated often arrive together. Wait until the
            // child IsVisible values have propagated and read the current tab.
            _displaySync ??= Dispatcher.InvokeAsync(() =>
            {
                _displaySync = null;
                SetSelectedDisplay(DesktopPageRefresh.For(this));
            }, DispatcherPriority.Loaded);
        }

        private void SetSelectedDisplay(DesktopDisplay display)
        {
            if (!_displayReady) return;
            switch (_activePage)
            {
                case "overview": OverviewView.SetDisplay(display); break;
                case "datacenter": DataCenterView.SetDisplay(display); break;
                case "launch": LaunchView.SetDisplay(display); break;
                case "sessions": LobbyView.SetListDisplay(display); break;
                case "settings": SettingsView.SetReviewDisplay(display); break;
            }
        }

        private void SyncLobbyVisibility()
        {
            if (_activePage == "sessions" && IsVisible && WindowState != WindowState.Minimized)
                LobbyView.OnPageActivated();
            else
                LobbyView.OnPageDeactivated();
        }

        private void SyncPluginRepositoryVisibility()
        {
            if (_activePage == "plugins" && IsVisible && WindowState != WindowState.Minimized)
                PluginRepositoryView.OnPageActivated();
            else
                PluginRepositoryView.OnPageDeactivated();
        }

        private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void BtnMax_Click(object sender, RoutedEventArgs e) => ToggleMax();

        private void ToggleMax()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            // ★ 不要再改 RootLayer.Margin：任何非 0 边距都会在内侧露出一圈窗口底色。
            //   圆角由 DWM 负责，内容铺满即可。
            RootLayer.Margin = new Thickness(0);
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (!_allowCloseForExit && !App.Config.Settings.MinimizeToTray && Application.Current is App app)
            {
                e.Cancel = true;
                app.ExitApp();
                return;
            }

            CloseSidebarSubmenu();
            CloseRdpNavigation();
            _navOverlayWindow?.HideOverlay();
            SaveWindowSize();
            if (_allowCloseForExit) return;

            // 关闭窗口时一定要放开鼠标、恢复系统设置
            try { SoulLink.Services.PointerAcceleration.ForceRestore(); } catch { }

            if (App.Config.Settings.MinimizeToTray && Application.Current != null)
            {
                // 关闭 = 收进托盘常驻，后台命令依然可执行
                e.Cancel = true;
                Hide();
                LogBus.Info("已最小化到托盘，后台命令仍然可用。");
            }
        }

        internal async Task PrepareForExitAsync()
        {
            var retirement = ConsoleView.CloseNativeTabsForExitAsync();
            try
            {
                IsEnabled = false;
                try { PointerAcceleration.ForceRestore(); } catch { }
                _updateWindow?.Close();
            }
            finally { await retirement; }
        }

        public void ForceClose()
        {
            _allowCloseForExit = true;
            _automationScheduler?.Dispose();
            try { ConsoleView.DisposeConsoles(); } catch { }
            Close();
        }

        /// <summary>从“在线会话”跳到“会话进程”。</summary>
        public void OpenProcessesOf(SessionInfo session)
        {
            foreach (var kv in _pages)
                kv.Value.Visibility = kv.Key == "procs" ? Visibility.Visible : Visibility.Collapsed;
            NavigateTo("procs");
            ProcsView.FocusSession(session);
        }

        private void SaveSessionAsAction(SessionInfo session)
        {
            var draft = new ActionItem
            {
                Name = "",
                Kind = ActionKind.Launch
            };
            var dlg = new ActionEditorWindow(null, App.Config) { Owner = this };
            dlg.PresetAccount(session.UserName);
            if (dlg.ShowDialog() == true)
            {
                App.Config.Actions.Add(dlg.Result);
                ConfigStore.Save(App.Config);
                LaunchView.ReloadActions();
                LaunchView.Activate();
                LogBus.Ok("已保存动作「" + dlg.Result.Name + "」");
            }
        }

        // ── 导航 ──────────────────────────────────────────────────────────────

        /// <summary>当前所在页面（用于导航按钮高亮）。</summary>
        private string _activePage = "overview";

        private void OpenUpdateTab(Button tab)
        {
            if (tab.Tag is not string tag || !tab.IsEnabled || tab.Visibility != Visibility.Visible) return;
            bool upload = ReferenceEquals(tab, RouteUploadButton);
            if (upload && !RouteRepository.UploadVisible(RouteRepository.CurrentCatalog())) return;
            if (tag == "routeupdate") _showLocalRoutes = ReferenceEquals(tab, RouteLocalButton);
            if (_activePage != tag) NavigateTo(tag);
            else if (tag == "routeupdate") RefreshRoutePage();
            if (_activePage == tag && upload && RouteRepositoryHost.Content is RouteRepositoryPage page)
            {
                page.FocusUpload();
                System.Windows.Controls.Primitives.Selector.SetIsSelected(RouteSelectableButton, false);
                System.Windows.Controls.Primitives.Selector.SetIsSelected(RouteUploadButton, true);
            }
        }

        private void RefreshRouteUploadEntry()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshRouteUploadEntry);
                return;
            }
            RouteUploadButton.Visibility = RouteRepository.UploadVisible(RouteRepository.CurrentCatalog())
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SetLocalRouteViewActive(bool active)
        {
            if (_localRouteActive == active) return;
            _localRouteActive = active;
            if (RouteUpdateHost.Content is FrameworkElement view) _localRouteModule?.SetLobbyViewActive(view, active);
        }

        private void RefreshRoutePage()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshRoutePage);
                return;
            }
            var plugin = DesktopPlugins.GetActive(DesktopPlugins.RouteUpdateId);
            if (!ReferenceEquals(_localRouteModule, plugin))
            {
                SetLocalRouteViewActive(false);
                RouteUpdateHost.Content = null;
                _localRouteModule = plugin;
            }
            bool replacing = DesktopPlugins.IsReplacingModule(DesktopPlugins.RouteUpdateId) && DesktopPlugins.IsSignedIn;
            bool localAvailable = plugin != null || replacing;
            RouteLocalButton.Visibility = localAvailable ? Visibility.Visible : Visibility.Collapsed;
            bool visible = _activePage == "routeupdate";
            RefreshRouteUploadEntry();
            bool showLocal = localAvailable && _showLocalRoutes;
            bool showRepository = visible && !showLocal;
            System.Windows.Controls.Primitives.Selector.SetIsSelected(RouteLocalButton, visible && showLocal);
            System.Windows.Controls.Primitives.Selector.SetIsSelected(RouteSelectableButton, showRepository);
            System.Windows.Controls.Primitives.Selector.SetIsSelected(RouteUploadButton, false);
            RouteRepositoryHost.Visibility = showLocal ? Visibility.Collapsed : Visibility.Visible;
            RouteUpdateHost.Visibility = showLocal ? Visibility.Visible : Visibility.Collapsed;
            if (showRepository && RouteRepositoryHost.Content == null) RouteRepositoryHost.Content = new RouteRepositoryPage();
            if (RouteRepositoryHost.Content is RouteRepositoryPage page) page.SetActive(showRepository);
            if (visible && showLocal && plugin != null && RouteUpdateHost.Content == null)
                RouteUpdateHost.Content = DesktopPlugins.CreateModuleView(plugin);
            if (visible && showLocal && plugin == null && replacing && RouteUpdateHost.Content == null)
                RouteUpdateHost.Content = new TextBlock { Text = "正在切换插件版本…", Margin = new Thickness(16) };
            SetLocalRouteViewActive(visible && showLocal && plugin != null);
        }

        /// <summary>切页：只改 Visibility + 高亮图标，不重建页面。</summary>
        private void RefreshMiyousheModules()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshMiyousheModules);
                return;
            }
            ExperimentalBadge.Visibility = ExperimentalModule.Enabled ? Visibility.Visible : Visibility.Collapsed;
            RefreshModuleNavigation();
            MessageShortcut.Visibility = NavMessages.Visibility = MessageCenterPage.Available ? Visibility.Visible : Visibility.Collapsed;
            if (_activePage == "messages")
            {
                if (MessageCenterPage.Available) MessageCenterView.Refresh();
                else SetActivePage("overview");
            }
            bool available = MiyousheModules.AnyEnabled;
            NavMiyoushe.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            if (_activePage != "miyoushe") return;
            if (available) MiyousheModuleView.RefreshModules();
            else SetActivePage("overview");
        }

        private void SetActivePage(string tag, string? accountId = null)
        {
            CloseSidebarSubmenu();
            if (tag == "automation") tag = "launch";
            bool openAnalysis = tag == "analysis";
            bool openRunLog = tag == "runlog";
            if (openAnalysis || openRunLog) tag = "datacenter";
            if (tag == "messages" && !MessageCenterPage.Available) return;
            if (tag == "miyoushe" && !MiyousheModules.AnyEnabled) return;
            if (tag == TrustPageKey && GetTrustModule() == null) return;
            if (tag == GroupPageKey && GroupPage.GroupId == null) return;
            if (tag == "routeupload") tag = "routeupdate";
            if (tag == BgiJsPageKey && !DesktopPlugins.IsModuleRunning(DesktopPlugins.BgiJsRepositoryId)) tag = "update";
            if (!_pages.ContainsKey(tag)) return;

            if (tag != "messages" && _activePage == "messages") MessageCenterView.SetActive(false);
            if (tag != "overview" && _activePage == "overview") OverviewView.OnPageDeactivated();
            if (tag != "miyoushe" && _activePage == "miyoushe") MiyousheModuleView.OnPageDeactivated();
            if (tag != TrustPageKey && _activePage == TrustPageKey) DetachTrustModule();
            if (tag != GroupPageKey && _activePage == GroupPageKey) GroupPage.ClearGroup();
            if (tag != "datacenter" && _activePage == "datacenter") DataCenterView.OnPageDeactivated();
            if (tag != "feedback" && _activePage == "feedback") FeedbackView.OnPageDeactivated();
            if (tag != "settings" && _activePage == "settings") SettingsView.OnPageDeactivated();
            if (tag != "launch" && _activePage == "launch")
            {
                LaunchView.SetDisplay(DesktopDisplay.Hidden);
                LaunchView.SetTrustEntriesActive(false);
            }
            if (tag != "update" && _activePage == "update") UpdateView.SetTrustEntriesActive(false);

            // ★ 离开控制台页必须先退全屏：全屏下导航已收纳，但自动化/热键仍可能
            //   触发切页——那样其它页面会在全屏窗口里铺开且没有返回入口。
            if (tag != "console")
            {
                try { ConsoleView.ExitFullScreenIfActive(); } catch { }
            }

            if (tag == "console") GlassResponseLayer.Clear();
            foreach (var kv in _pages)
                kv.Value.Visibility = kv.Key == tag ? Visibility.Visible : Visibility.Collapsed;

            bool changedPage = _activePage != tag;
            if (changedPage)
            {
                if (_activePage == "rdp-settings") ConfigStore.ConfigurationChanged -= OnRdpSettingsConfigurationChanged;
                if (tag == "rdp-settings") ConfigStore.ConfigurationChanged += OnRdpSettingsConfigurationChanged;
            }
            _activePage = tag;
            if (_drawer != null && !Equals(ThemeScreen.SelectedValue, tag)) ThemeScreen.SelectedValue = tag;
            RefreshSceneBanner();
            _displayReady = true;
            if (changedPage && tag != "console" && tag != "rdp-settings") RevealSection(_pages[tag]);
            else QueueGlassClip();
            UpdateSection.Visibility = tag is "update" or "routeupdate" or BgiJsPageKey ? Visibility.Visible : Visibility.Collapsed;
            UpdateRailHighlight();



            RefreshResponsiveNavigation();

            // ★ 控制台页切走时暂停它的 150ms 保护层看门狗：
            //   本页只切 Visibility，不会触发 Unloaded，看门狗会一直空转
            //   （每秒 6.7 次唤醒线程池）。RDP 画面不可见时检查毫无意义。
            if (tag != "console")
            {
                try { ConsoleView.OnPageDeactivated(); } catch { }
            }

            SyncLobbyVisibility();
            SyncPluginRepositoryVisibility();
            RefreshRoutePage();
            RefreshBgiJsPage();

            switch (tag)
            {
                case "overview": OverviewView.OnPageActivated(); break;
                case "console":
                    // ★ Activate() 里有初始化逻辑（建列表、挂会话监控、Broker 重置），
                    //   不能因为要恢复看门狗就跳过它。
                    ConsoleView.Activate();
                    ConsoleView.OnPageActivated();
                    break;
                case "rdp-settings": SelectRdpSettingsUser(accountId); break;
                case "messages": MessageCenterView.SetActive(true); break;
                case "miyoushe": MiyousheModuleView.OnPageActivated(); break;
                case TrustPageKey: RefreshTrustModulePage(); break;
                case GroupPageKey: break;
                case "datacenter":
                    if (openRunLog) { DataCenterView.OpenRunLog(); break; }
                    DataCenterView.OnPageActivated(accountId);
                    if (openAnalysis) DataCenterView.OpenRunAnalysisFromNavigation();
                    break;
                case "launch":
                    LaunchView.SetTrustEntriesActive(true);
                    LaunchView.Activate(accountId);
                    LaunchView.SetDisplay(DesktopPageRefresh.For(this));
                    break;
                case "tools": MoreToolsView.Refresh(RailTools); break;
                case "remote": RemoteView.ReloadAsync(); break;
                case "update":
                    UpdateView.SetTrustEntriesActive(true);
                    UpdateView.Reload();
                    break;
                case "routeupdate": break;
                case BgiJsPageKey: break;
                case "sessions": break;
                case "procs": ProcsView.Activate(); break;
                case "cli": CliView.Activate(); break;
                case "plugins": break;
                case "feedback": FeedbackView.OnPageActivated(); break;
                case "settings":
                    SettingsView.Activate();
                    SettingsView.OnPageActivated();
                    break;
                default: LaunchView.Activate(); break;
            }
        }

        /// <summary>高亮左侧图标栏里当前所在的页。</summary>
        private void UpdateRailHighlight()
        {
            string section = _activePage switch
            {
                GroupPageKey => "module/" + GroupPage.GroupId,
                "routeupdate" or BgiJsPageKey => "update",
                _ => _activePage
            };
            bool nested = RailTools.Children.OfType<Button>().Any(button => Equals(button.Tag, section));
            if (nested && RailTools.Visibility != Visibility.Visible) section = "tools";
            foreach (var button in RailIcons.Children.OfType<Button>().Concat(RailTools.Children.OfType<Button>()))
                System.Windows.Controls.Primitives.Selector.SetIsSelected(button, Equals(button.Tag, section));
            System.Windows.Controls.Primitives.Selector.SetIsSelected(UpdateBgiTab, _activePage == "update");
            System.Windows.Controls.Primitives.Selector.SetIsSelected(UpdateBgiJsTab, _activePage == BgiJsPageKey);
        }

        private void ReturnToConsole_Click(object sender, RoutedEventArgs e) => NavigateTo("console");

        internal void OpenRdpUserSettings(string accountId) => SetActivePage("rdp-settings", accountId);

        private void NavigateToRdpUserConfiguration() => SetActivePage("rdp-settings", ConsoleView.CurrentRdpAccountId);

        private sealed record RdpSettingsUser(string? AccountId, string Name)
        {
            public bool IsChecked { get; set; }
            public string SelectionName => "选择 " + Name;
        }

        private void AddRdpUser_Click(object sender, RoutedEventArgs e) =>
            ConsoleView.BtnAddUser.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        private void SelectRdpSettingsUser(string? accountId)
        {
            var user = RefreshRdpSettingsUsers(accountId, scrollToSelection: true);
            ShowRdpSettingsUser(user.AccountId);
        }

        private RdpSettingsUser RefreshRdpSettingsUsers(string? accountId, bool scrollToSelection = false)
        {
            var users = ConsoleView.SettingsAccounts()
                .Select(account => new RdpSettingsUser(account.Id, account.Name)
                    { IsChecked = ConsoleView.IsRdpOpenSelected(account.Id) })
                .Prepend(new RdpSettingsUser(null, "通用设置")).ToArray();
            var previous = RdpSettingsUsers.ItemsSource as RdpSettingsUser[];
            bool usersChanged = previous == null || !previous.SequenceEqual(users);
            if (!usersChanged) users = previous!;
            var selection = users.FirstOrDefault(user => user.AccountId == accountId) ?? users[0];

            _refreshingRdpSettingsUsers = true;
            try
            {
                if (usersChanged) RdpSettingsUsers.ItemsSource = users;
                RdpSettingsUsers.SelectedItem = selection;
            }
            finally { _refreshingRdpSettingsUsers = false; }
            if (usersChanged || scrollToSelection) RdpSettingsUsers.ScrollIntoView(selection);
            UpdateRdpSettingsOpenSelectedButton();
            return selection;
        }

        private void OnRdpSettingsConfigurationChanged(AppConfig _)
        {
            // Let the operation that saved the configuration finish updating the console rows.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_activePage != "rdp-settings" || !PageRdpSettings.IsVisible) return;
                string? accountId = (RdpSettingsUsers.SelectedItem as RdpSettingsUser)?.AccountId;
                var selection = RefreshRdpSettingsUsers(accountId);
                if (selection.AccountId != accountId) ShowRdpSettingsUser(selection.AccountId);
            }));
        }

        private void RdpSettingsUsers_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_refreshingRdpSettingsUsers && RdpSettingsUsers.SelectedItem is RdpSettingsUser user)
                ShowRdpSettingsUser(user.AccountId);
        }

        private void RdpSettingsUserCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_refreshingRdpSettingsUsers || sender is not CheckBox check ||
                check.DataContext is not RdpSettingsUser { AccountId: { } id } user || user.IsChecked == (check.IsChecked == true))
                return;
            user.IsChecked = ConsoleView.SetRdpOpenSelected(id, check.IsChecked == true);
            check.SetCurrentValue(CheckBox.IsCheckedProperty, user.IsChecked);
            UpdateRdpSettingsOpenSelectedButton();
        }

        private void UpdateRdpSettingsOpenSelectedButton()
        {
            int count = RdpSettingsUsers.Items.OfType<RdpSettingsUser>().Count(user => user.IsChecked);
            BtnOpenRdpSettingsSelected.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            BtnOpenRdpSettingsSelected.Content = $"打开所选 {count} 个画面";
        }

        private async void OpenRdpSettingsSelected_Click(object sender, RoutedEventArgs e)
        {
            BtnOpenRdpSettingsSelected.IsEnabled = false;
            try { await ConsoleView.OpenSelectedRdpViewsAsync(); }
            finally
            {
                BtnOpenRdpSettingsSelected.IsEnabled = true;
                if (_activePage == "rdp-settings")
                    RefreshRdpSettingsUsers((RdpSettingsUsers.SelectedItem as RdpSettingsUser)?.AccountId);
            }
        }

        private void ShowRdpSettingsUser(string? accountId)
        {
            bool general = accountId == null;
            RdpSettingsHost.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
            RdpAccountHost.Visibility = general ? Visibility.Collapsed : Visibility.Visible;
            if (general) ConsoleView.RefreshStandaloneGeneralSettings();
            else ConsoleView.ShowAccountSettingsForManualRdp(accountId!);
            RevealSection(general ? RdpSettingsHost : RdpAccountHost);
        }

        internal Task<(bool Ok, string Message)> RunOverviewActionAsync(ActionItem action) => LaunchView.RunOverviewActionAsync(action);
        internal void CreateOverviewAction(Account account) => LaunchView.CreateOverviewAction(account);
        internal void ReloadManagedQuickActions() => LaunchView.ReloadActions();
        internal void RefreshOverviewQuickActions() => OverviewView.RefreshQuickActions();
        internal void CreateOverviewFlow(Account account) => LaunchView.CreateOverviewFlow(account);
        internal void EditOverviewFlow(AutomationFlow flow, Account account) => LaunchView.EditOverviewFlow(flow, account);
        internal void EditOverviewProfile(AutomationProfile profile, Action onChanged)
        {
            if (_legacyProfileEditor != null)
            {
                _legacyProfileEditor.Activate();
                return;
            }

            var config = App.Config;
            if (!config.AutomationProfiles.Contains(profile)) return;
            var editor = new LegacyAutomationProfileWindow(config, profile) { Owner = this };
            _legacyProfileEditor = editor;
            editor.ProfileChanged += onChanged;
            editor.Closed += (_, _) =>
            {
                editor.ProfileChanged -= onChanged;
                _legacyProfileEditor = null;
            };
            editor.Show();
        }

        internal void NavigateToMessages(string module)
        {
            SetActivePage("messages");
            if (_activePage == "messages") MessageCenterView.Select(module);
        }

        internal void NavigateToMiyoushe(string region)
        {
            SetActivePage("miyoushe");
            if (_activePage == "miyoushe") MiyousheModuleView.SelectRegion(region);
        }

        internal void NavigateToAccountData(string accountId) => SetActivePage("datacenter", accountId);
        internal void NavigateToAccountActions(string? accountId)
        {
            SetActivePage("launch", accountId);
            LaunchView.ActionMode.IsChecked = true;
        }

        internal void NavigateToFlowManagement()
        {
            SetActivePage("launch");
            LaunchView.FlowMode.IsChecked = true;
        }

        public void NavigateTo(string tag)
        {
            SetActivePage(tag);
        }

        /// <summary>启动时直接跳到指定页（供调试/命令行使用）。</summary>
        public void NavigateToStartup(string tag)
        {
            try
            {
                _startupPageApplied = true;
                SetActivePage(tag);
                App.Breadcrumb("NavigateToStartup -> " + tag);
            }
            catch (Exception ex) { App.Breadcrumb("NavigateToStartup FAILED: " + ex.Message); }
        }


        /// <summary>从「在线会话」直接把某个会话接进中控台。</summary>
        private async void ConnectToConsole(SessionInfo session)
        {
            try
            {
                NavigateTo("console");
                await ConsoleView.AddSessionAsync(session);
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("MainWindow.ConnectToConsole", ex);
                LogBus.Error("接入中控台失败", ex.Message);
            }
        }
    }
}
