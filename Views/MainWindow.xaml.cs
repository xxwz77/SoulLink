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
        private bool _closingToTray;
        private bool _initialized;
        private bool _suppressNav;
        private AutomationScheduler? _automationScheduler;
        private LegacyAutomationProfileWindow? _legacyProfileEditor;
        private SoulLink.Services.OwnedOverlayWindow? _navOverlayWindow;
        private bool _navDockedInOverlay;
        private DispatcherTimer? _navAnimationSync;

        /// <summary>浮层上一次同步过的尺寸。用于判定"动画已停"，停掉 16ms 定时器。</summary>
        private double _navLastSyncedWidth = -1;
        private double _navLastSyncedHeight = -1;
        private DateTime _navRailExpandStartedAt;
        private bool _navOverlayHidePending;
        private int _navTransitionVersion;
        private bool _navStartupLayout = true;

        public MainWindow()
        {
            InitializeComponent();
            InitializeSidebarSubmenus();
            ApplyMainPageCardTheme();

            // ── ★ 必须是非分层窗口 ──
            // 实测：AllowsTransparency=True 的分层窗口里，RDP ActiveX 控件能连上、
            // 会话也是 Active，但**画面永远全黑**（WPF 空域限制在分层窗口下的表现）。
            // 所以这里默认不开透明，改用不透明的深色底 + 圆角裁剪。
            ApplyOpaqueMode();

            _pages["overview"] = PageOverview;
            _pages["launch"] = PageLaunch;
            _pages["console"] = PageConsole;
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
                if (PageMiyoushe.Children.Count != 0) MiyousheModuleView.OnPageDeactivated();
                if (PageMessages.Children.Count != 0) MessageCenterView.SetActive(false);
                DetachTrustModule();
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
            _pages["procs"] = PageProcs;
            _pages["cli"] = PageCli;
            _pages["miyoushe"] = PageMiyoushe;
            _pages["messages"] = PageMessages;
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
            SilentUpdateCheck();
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
            Loaded += (_, __) => ThemeManager.Apply();
            Closing += MainWindow_Closing;
            StateChanged += (_, __) => { UpdateMaxGlyph(); SyncUiVisible(); };
            // ★ 最小化到托盘走的是 Hide()，它**不触发 StateChanged**，
            //   必须单独监听 IsVisibleChanged，否则"隐藏后还在重绘"的 bug 又回来了。
            IsVisibleChanged += (_, __) => SyncUiVisible();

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
            ConsoleView.ViewPage.IsVisibleChanged += (_, e) => Backdrop.SetRemoteViewVisible((bool)e.NewValue);
            Backdrop.SetRemoteViewVisible(ConsoleView.ViewPage.IsVisible);
            ConsoleView.AddRequested += () => NavigateTo("sessions");

            // ★ 3.3.49：自动化「会话操作」执行器桥接 —— 由控制台页真正掌握 RDP 控件。
            Services.FlowRunner.SessionOpBridge =
                (user, kind, wait) => ConsoleView.RunSessionOpAsync(user, kind, wait);
            Services.FlowRunner.AuthorizedSessionOpBridge =
                (user, kind, wait, authorize) => ConsoleView.RunSessionOpAsync(user, kind, wait, authorize: authorize);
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

            // 恢复上次的侧栏偏好
            try
            {
                _autoHide = state.NavAutoHide;
                AutoHideNavCheck.IsChecked = _autoHide;
                _navCollapsed = _autoHide || state.NavCollapsed;
                _navTextVisible = !_navCollapsed;
                NavRail.Width = _navCollapsed ? 56 : 210;
                NavColumn.Width = new GridLength(NavRail.Width);
                ApplyNavTextVisibility();
                UpdateRailHighlight();
            }
            catch { }

            _navStartupLayout = false;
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

            var state = RemoteLink.State;
            RemoteTitleAccount.Visibility = state.SignedIn ? Visibility.Visible : Visibility.Collapsed;
            RemoteTitleUsername.Text = state.SignedIn ? state.Username : "";
            RemoteTitleUsername.ToolTip = state.SignedIn ? state.Username : null;
            RemoteTitleAccount.ToolTip = state.UpgradeMessage.Length > 0 ? state.UpgradeMessage : null;
            RemoteTitleVipText.Text = state.TierLabel;
            RemoteTitleVipText.SetResourceReference(TextBlock.ForegroundProperty, state.Vip ? "AmberBrush" : "TextMuted");
            RemoteTitleVipBadge.SetResourceReference(Border.BorderBrushProperty, state.Vip ? "AmberBrush" : "StrokeMid");
            string membership = state.Vip ? "已开通 " + state.TierLabel : "未开通 VIP";
            RemoteTitleVipBadge.ToolTip = membership;
            System.Windows.Automation.AutomationProperties.SetName(RemoteTitleVipBadge, membership);
            PluginRepositoryView.OnAccountChanged(state.Endpoint, state.Username);
        }

        internal void ApplyMainPageCardTheme()
        {
            PreviewCardTransparency();
            _mainPageCards.ApplyTheme(PageHost.Resources);
        }

        internal void PreviewCardTransparency() => _mainPageCards.PreviewTransparency(App.Config.Settings.CardTransparency);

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
        private bool _fsNavWasCollapsed;
        private bool _chromeFullscreen;

        /// <summary>是否处于全屏 chrome 收纳状态。</summary>
        public bool IsChromeFullscreen => _chromeFullscreen;

        /// <summary>
        /// 收纳 / 还原主窗口 chrome，让中控台画面铺满整个窗口。
        ///
        /// ★ 侧栏若正展开在浮层里，先按「收起」处理：全屏下没有任何入口能再
        ///   展开它，而挂在浮层里的 NavRail 是独立 HWND，不受 WPF Visibility
        ///   管，会一直浮在画面上方。退出全屏后侧栏保持收起态（用户重新展开即可）。
        /// </summary>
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
                _fsNavWasCollapsed = _navCollapsed;

                if (!_navCollapsed || _navDockedInOverlay)
                    SetNavCollapsed(true, "进入全屏", animateTransition: false);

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

                if (!_fsNavWasCollapsed) SetNavCollapsed(false, "退出全屏", animateTransition: false);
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
            _navOverlayWindow?.HideForOwnerState();
            if (_autoHide) SetNavCollapsed(true, "主窗口失活");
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
        private const int HTCLIENT = 1;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);

        private IntPtr ResizeBorderHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_NCHITTEST && WindowState == WindowState.Normal && ResizeMode == ResizeMode.CanResize)
            {
                int packed = lParam.ToInt32();
                var screen = new Point((short)(packed & 0xFFFF), (short)((packed >> 16) & 0xFFFF));
                var point = PointFromScreen(screen);
                double grip = WindowChrome.GetWindowChrome(this)?.ResizeBorderThickness.Left ?? 6;
                bool left = point.X <= grip, right = point.X >= ActualWidth - grip;
                bool top = point.Y <= grip, bottom = point.Y >= ActualHeight - grip;
                int hit = top && left ? 13 : top && right ? 14
                    : bottom && left ? 16 : bottom && right ? 17
                    : left ? 10 : right ? 11 : top ? 12 : bottom ? 15 : HTCLIENT;
                if (hit != HTCLIENT)
                {
                    handled = true;
                    return new IntPtr(hit);
                }
            }

            if (msg == WM_SETCURSOR && WindowState == WindowState.Normal && ResizeMode == ResizeMode.CanResize)
            {
                int hit = (int)lParam & 0xFFFF;
                int cursor = hit is 10 or 11 ? 32644 : hit is 12 or 15 ? 32645
                    : hit is 13 or 17 ? 32643 : hit is 14 or 16 ? 32642 : 0;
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
            ConsoleView.QueueNativeStartupFromMainWindow();
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                await EnsureEngineAsync().ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() => LaunchView.RefreshSessions());
            });
        }

        private bool _startupPageApplied;

        internal bool TryShowStartupRdpPage(ConsolePage page)
        {
            if (App.IsNativeStartupQaFixture && ReferenceEquals(_offlineStartupConsole, page) &&
                IsVisible && WindowState != WindowState.Minimized)
            {
                page.Visibility = Visibility.Visible;
                return page.IsVisible;
            }
            if (!ReferenceEquals(ConsoleView,page) || !IsVisible || WindowState==WindowState.Minimized)
                return false;
            if (_activePage=="console") return true;
            if (_startupPageApplied || _activePage!="overview") return false;
            SetActivePage("console");
            return _activePage=="console";
        }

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
                if (ReferenceEquals(_updateCheck, check))
                {
                    _updateChecked = true;
                    _checkedRelease = release;
                    string? available = release != null && CloudUpdater.IsNewer(release) ? release.Version : null;
                    ApplyUpdateBadge(available);
                    if (available != null && _notifiedUpdateVersions.Add(available) && Application.Current is App app)
                        app.NotifyWindowsUpdate(available);
                }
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

        private static bool SkipAutomaticEngineSync =>
            Environment.GetEnvironmentVariable("SOULLINK_DEV_SKIP_ENGINE_SYNC") == "1" &&
            System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, ".soullink-dev"));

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
                    else if (!SkipAutomaticEngineSync && SystemLauncher.IsElevated &&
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

        // ── 侧栏折叠 ─────────────────────────────────────────────────────────

        /// <summary>侧栏是否启用「鼠标悬停展开」。</summary>
        private bool _autoHide = true;

        /// <summary>侧栏浮层当前是否展开。</summary>
        private bool _navCollapsed = true;

        /// <summary>悬停 2 秒后才展开的定时器。</summary>
        private System.Windows.Threading.DispatcherTimer? _hoverTimer;

        /// <summary>离开后延迟收起的定时器。</summary>
        private System.Windows.Threading.DispatcherTimer? _hideTimer;

        // ── 侧栏 ─────────────────────────────────────────────────────────────

        private void AutoHideNav_Changed(object sender, RoutedEventArgs e)
        {
            if (!_initialized) return;
            _autoHide = AutoHideNavCheck.IsChecked;
            SetNavCollapsed(_autoHide, "切换悬停展开");
            SaveNavPref();
        }

        private void BtnToggleNav_Click(object sender, RoutedEventArgs e)
        {
            SetNavCollapsed(!_navCollapsed, "手动切换");
            SaveNavPref();
        }

        private void RailIcon_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string tag }) return;
            NavigateTo(tag);
            if (_autoHide) SetNavCollapsed(true, "点图标切页");
        }

        private void UpdateTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string tag }) NavigateTo(tag);
        }

        /// <summary>
        /// 鼠标进入图标栏：**悬停 2 秒才展开**，避免鼠标划过就弹出来。
        /// 图标本身可以直接点击，不需要等。
        /// </summary>
        private void NavRail_MouseEnter(object sender, MouseEventArgs e)
        {
            if (!_autoHide || !_navCollapsed) return;
            CancelHideTimer();
            CancelHoverTimer();

            _hoverTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1200)
            };
            _hoverTimer.Tick += (_, __) =>
            {
                CancelHoverTimer();
                if (!_autoHide) return;
                if (!NavRail.IsMouseOver) return;
                SetNavCollapsed(false, "悬停 2 秒");
            };
            _hoverTimer.Start();
        }

        private void NavRail_MouseLeave(object sender, MouseEventArgs e)
        {
            CancelHoverTimer();
            if (!_autoHide) return;
            StartHideTimer();
        }

        private void NavPanel_MouseEnter(object sender, MouseEventArgs e)
        {
            CancelHideTimer();
        }

        private void NavPanel_MouseLeave(object sender, MouseEventArgs e)
        {
            if (!_autoHide) return;
            StartHideTimer();
        }

        private void StartHideTimer()
        {
            CancelHideTimer();
            _hideTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(320)
            };
            _hideTimer.Tick += (_, __) =>
            {
                CancelHideTimer();
                if (!_autoHide) return;
                if (NavRail.IsMouseOver || SidebarSubmenuInUse) return;
                SetNavCollapsed(true, "鼠标离开");
            };
            _hideTimer.Start();
        }

        private void CancelHideTimer()
        {
            var t = _hideTimer; _hideTimer = null;
            if (t != null) { try { t.Stop(); } catch { } }
        }

        private void CancelHoverTimer()
        {
            var t = _hoverTimer; _hoverTimer = null;
            if (t != null) { try { t.Stop(); } catch { } }
        }

        /// <summary>
        /// 展开 / 收起侧栏。展开时使用归主窗口所有的独立 HWND 浮层，
        /// 收起时把同一个 NavRail 放回主窗口，不复制导航按钮或业务逻辑。
        /// </summary>
        /// <summary>
        /// 当前页面是否含 HWND 空域（RDP 的 WindowsFormsHost）。
        ///
        /// ★ 只有中控台页才有。其余页面是纯 WPF，NavRail 留在主窗口里就能正常盖住内容，
        ///   根本不需要独立 HWND 浮层。
        ///
        /// ★ 为什么必须区分：用户实测「从别的菜单页切过来也会晃动，以左上角为原点缩放了一下」。
        ///   根因就是无论在哪一页，点导航都会触发侧栏悬停展开，
        ///   而展开会把 NavRail 从主窗口摘下、塞进一个 owned 独立 HWND
        ///   （OwnedOverlayWindow，见其注释：WPF ZIndex 盖不住 HWND 子窗口）。
        ///   主窗口本身是 AllowsTransparency=True 的分层窗口，
        ///   再挂一个带 alpha 的 owned 窗口会让 DWM 重算整块重定向表面，
        ///   右侧内容就整体跳一下 —— 看起来就是「按左上角缩了一下」。
        ///
        ///   2.11.0 没有这套浮层侧栏，所以没有这个现象。
        /// </summary>
        private bool PageNeedsOverlayNav()
        {
            return _autoHide && string.Equals(_activePage, "console", StringComparison.OrdinalIgnoreCase);
        }

        private void EnsureNavOverlayWindow()
        {
            if (NavHomeHost == null) return;
            if (_navOverlayWindow == null)
            {
                // 此时 NavRail 仍在主窗口，用隐藏的原位 Grid 保存物理定位锚点。
                SideNavHost.Children.Remove(NavRail);
                NavRail.VerticalAlignment = VerticalAlignment.Stretch;
                NavHomeHost.Height = SideNavHost.ActualHeight;
                _navOverlayWindow = new SoulLink.Services.OwnedOverlayWindow(
                    this, NavHomeHost, NavRail, "展开导航浮层");
                _navDockedInOverlay = true;
                return;
            }
            if (_navDockedInOverlay) return;

            // 快速收展可能让一次 Hide() 的排队在再次展开后才完成。
            // 原生浮层存活期间只隐藏内容；重新显示前必须显式重新挂载 NavRail。
            if (SideNavHost.Children.Contains(NavRail)) SideNavHost.Children.Remove(NavRail);
            NavRail.VerticalAlignment = VerticalAlignment.Stretch;
            NavHomeHost.Height = SideNavHost.ActualHeight;
            _navOverlayWindow.Content = NavRail;
            _navDockedInOverlay = true;
        }

        private void RestoreNavRail()
        {
            if (!_navDockedInOverlay) return;
            _navOverlayWindow?.HideOverlay();
            if (_navOverlayWindow != null) _navOverlayWindow.Content = null;
            NavRail.ClearValue(FrameworkElement.WidthProperty);
            NavRail.Width = _navCollapsed ? 56 : 210;
            Grid.SetColumn(NavRail, 0);
            Grid.SetColumnSpan(NavRail, 2);
            SideNavHost.Children.Add(NavRail);
            _navDockedInOverlay = false;
        }

        private void BeginNavOverlaySync(bool expanding)
        {
            _navTransitionVersion++;
            if (_navAnimationSync == null)
            {
                _navAnimationSync = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _navAnimationSync.Tick += (_, __) =>
                {
                    if (_navCollapsed)
                    {
                        if (_navOverlayWindow?.IsVisible == true)
                        {
                            if (_navOverlayHidePending) return;
                            _navOverlayHidePending = true;
                            int transition = _navTransitionVersion;
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (transition != _navTransitionVersion || !_navCollapsed) return;
                                RestoreNavRail();
                            }), System.Windows.Threading.DispatcherPriority.Render);
                        }
                        else if (_navDockedInOverlay) RestoreNavRail();
                        if (!_navDockedInOverlay)
                        {
                            _navAnimationSync?.Stop();
                            _navOverlayHidePending = false;
                        }
                        return;
                    }
                    EnsureNavOverlayWindow();
                    NavHomeHost.Height = SideNavHost.ActualHeight;
                    _navOverlayWindow?.UpdateOverlaySize(NavRail.ActualWidth, SideNavHost.ActualHeight);
                    _navOverlayWindow?.BringToFront();
                    if (_navRailExpandStartedAt == DateTime.MinValue) _navRailExpandStartedAt = DateTime.UtcNow;

                    // ★ 稳定即停表：动画跑完、浮层尺寸不再变化之后继续按 16ms 唤醒
                    //   只是在空转（每帧 EnsureNavOverlayWindow + BringToFront），
                    //   而这个 UI 线程同时还要喂 RDP 控制台的焦点/热键路径。
                    //   停表后只要尺寸真变了，SizeChanged / 失活 / 重排会重新起来。
                    double w = NavRail.ActualWidth;
                    double h = SideNavHost.ActualHeight;
                    bool sized = Math.Abs(w - _navLastSyncedWidth) < 0.5 && Math.Abs(h - _navLastSyncedHeight) < 0.5;
                    bool animationSettled = (DateTime.UtcNow - _navRailExpandStartedAt).TotalMilliseconds > 450;
                    if (animationSettled && sized)
                    {
                        _navAnimationSync?.Stop();
                        _navRailExpandStartedAt = DateTime.MinValue;
                        // 清除动画的 hold 值，避免下一轮展开继承上一次中间帧宽度。
                        NavRail.BeginAnimation(FrameworkElement.WidthProperty, null);
                        NavRail.Width = w;
                        _navOverlayWindow?.UpdateOverlaySize(w, h);
                        _navLastSyncedWidth = w;
                        _navLastSyncedHeight = h;
                        return;
                    }
                    _navLastSyncedWidth = w;
                    _navLastSyncedHeight = h;
                };
            }
            _navOverlayHidePending = false;
            _navRailExpandStartedAt = expanding ? DateTime.UtcNow : DateTime.MinValue;
            if (expanding)
            {
                EnsureNavOverlayWindow();
                NavHomeHost.Height = SideNavHost.ActualHeight;
                // Show the 56px rail immediately, before the first animation frame.
                // Waiting for ActualWidth > 56 leaves the requested overlay hidden
                // indefinitely because its content is not in the main visual tree yet.
                double initialWidth = NavRail.ActualWidth > 0 ? NavRail.ActualWidth : 56;
                _navOverlayWindow?.ShowOverlay(initialWidth, SideNavHost.ActualHeight);
                _navOverlayWindow?.BringToFront();
            }
            _navAnimationSync.Start();
        }

        /// <summary>连接/注销动画显示或重排时调用，保持展开导航位于最上层。</summary>
        internal void BringNavigationToFront()
        {
            if (!_navCollapsed && _navDockedInOverlay)
            {
                _navOverlayWindow?.BringToFront();
                // ★ 定时器现在会在稳定后自停，重排时必须显式再拉起来，
                //   否则浮层尺寸会停在旧值上（视觉上是"侧栏压住内容"）。
                RestartNavOverlaySync();
            }
        }

        /// <summary>按需重新启动浮层同步（已停才启动；正在跑就让它自己跑完）。</summary>
        private void RestartNavOverlaySync()
        {
            if (_navAnimationSync == null) return;
            if (_navCollapsed) return;
            if (_navAnimationSync.IsEnabled) return;
            _navRailExpandStartedAt = DateTime.MinValue;
            _navAnimationSync.Start();
        }

        private void SetNavCollapsed(bool collapsed, string reason, bool animateTransition = true)
        {
            if (_navStartupLayout) return;
            if (_navCollapsed != collapsed) CloseSidebarSubmenu();
            CancelHideTimer();
            CancelHoverTimer();

            bool changed = _navCollapsed != collapsed;
            _navCollapsed = collapsed;

            try
            {
                // ★ 只有含 RDP 空域的页面才用独立 HWND 浮层。
                //   其它页面在主窗口内直接改宽度，完全不碰窗口合成表面 ——
                //   这样切页/悬停都不会再出现"整体按左上角缩放一下"。
                bool useOverlay = PageNeedsOverlayNav();
                if (!collapsed && useOverlay) EnsureNavOverlayWindow();
                if (collapsed && !useOverlay) RestoreNavRail();

                const double collapsedWidth = 56;
                const double expandedWidth = 210;
                double target = collapsed ? collapsedWidth : expandedWidth;
                if (!_chromeFullscreen)
                    NavColumn.Width = new GridLength(_autoHide ? collapsedWidth : target);

                double currentWidth = NavRail.ActualWidth > 0 ? NavRail.ActualWidth : target;
                NavRail.BeginAnimation(FrameworkElement.WidthProperty, null);
                NavRail.Width = target;
                if (!animateTransition)
                {
                    _navTransitionVersion++;
                    _navAnimationSync?.Stop();
                    _navOverlayHidePending = false;
                }
                bool animate = animateTransition && _autoHide && !ThemeManager.AnimationsDisabled;
                if (animate && Math.Abs(currentWidth - target) > .5)
                {
                    var animation = new DoubleAnimation(currentWidth, target, TimeSpan.FromMilliseconds(160))
                    {
                        FillBehavior = FillBehavior.Stop,
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    NavRail.BeginAnimation(FrameworkElement.WidthProperty, animation);
                }

                if (useOverlay)
                {
                    if (animate) BeginNavOverlaySync(!collapsed);
                    else if (collapsed) RestoreNavRail();
                    else
                    {
                        _navOverlayWindow?.ShowOverlay(target, SideNavHost.ActualHeight);
                        _navOverlayWindow?.BringToFront();
                        if (!animateTransition)
                            Dispatcher.InvokeAsync(() =>
                            {
                                if (_chromeFullscreen || _navCollapsed || !_navDockedInOverlay) return;
                                NavHomeHost.Height = SideNavHost.ActualHeight;
                                _navOverlayWindow?.UpdateOverlaySize(target, SideNavHost.ActualHeight);
                            }, DispatcherPriority.Loaded);
                    }
                }

                _navTextVisible = !collapsed;
                ApplyNavTextVisibility();
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("MainWindow.SetNavCollapsed", ex);
            }

            UpdateNavSurfaceShape(collapsed);

            if (HamburgerGlyph != null)
                HamburgerGlyph.Text = collapsed ? "\uE700" : "\uE76B";

            if (changed) App.Breadcrumb("侧栏 " + (collapsed ? "收起" : "展开") + " · " + reason);
        }

        /// <summary>供 ThemeManager 读取当前侧栏状态（主题刷新时要用）。</summary>
        internal bool IsNavCollapsedForTheme => _navCollapsed;

        /// <summary>侧栏文字是否应显示（与栏宽同步）。</summary>
        private bool _navTextVisible;
        /// <summary>按当前状态刷新侧栏文字显隐。</summary>
        private void ApplyNavTextVisibility()
        {
            var vis = _navTextVisible ? Visibility.Visible : Visibility.Collapsed;
            foreach (var label in new[]
            {
                NavTextOverview, NavTextDataCenter, NavTextConsole, NavTextRemote, NavTextMiyoushe, NavTextMessages, NavTextUpdate,
                NavTextProcs, NavTextSessions, NavTextCli, NavTextPluginRepository, NavTextFeedback, NavTextSettings
            })
                label.Visibility = vis;
        }

        internal void UpdateNavSurfaceShape(bool collapsed)
        {
            NavRail.CornerRadius = new CornerRadius(0);
        }

        private void SaveNavPref()
        {
            try
            {
                var st = ConfigStore.LoadState();
                st.NavCollapsed = _navCollapsed;
                st.NavAutoHide = _autoHide;
                ConfigStore.SaveState(st);
            }
            catch { }
        }

        // ── 窗口按钮 ──────────────────────────────────────────────────────────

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
            try
            {
                bool visible = IsVisible && WindowState != WindowState.Minimized;
                Services.AccountStateCenter.SetUiVisible(visible);
                SyncLobbyVisibility();
                SyncPluginRepositoryVisibility();
            }
            catch { }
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

        private void UpdateMaxGlyph()
        {
            if (BtnMax?.Content is TextBlock tb)
                tb.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            _navAnimationSync?.Stop();
            _navOverlayWindow?.HideOverlay();
            SaveWindowSize();
            if (_closingToTray) return;

            // 关闭窗口时一定要放开鼠标、恢复系统设置
            try { SoulLink.Services.PointerAcceleration.ForceRestore(); } catch { }
            try { System.Windows.Forms.Cursor.Show(); } catch { }

            if (App.Config.Settings.MinimizeToTray && Application.Current != null)
            {
                // 关闭 = 收进托盘常驻，后台命令依然可执行
                e.Cancel = true;
                _closingToTray = false;
                Hide();
                LogBus.Info("已最小化到托盘，后台命令仍然可用。");
            }
        }

        public void ForceClose()
        {
            _closingToTray = true;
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

        private void RouteMode_Click(object sender, RoutedEventArgs args)
        {
            _showLocalRoutes = ReferenceEquals(sender, RouteLocalButton);
            RefreshRoutePage();
        }

        private void RouteUpload_Click(object sender, RoutedEventArgs args)
        {
            _showLocalRoutes = false;
            RefreshRoutePage();
            if (RouteRepositoryHost.Content is RouteRepositoryPage page) page.FocusUpload();
        }

        private void RefreshRouteUploadEntry()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshRouteUploadEntry);
                return;
            }
            RouteUploadButton.Visibility = _activePage == "routeupdate" && RouteRepository.UploadVisible(RouteRepository.CurrentCatalog())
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
            RouteLocalButton.SetResourceReference(Control.ForegroundProperty, showLocal ? "DesktopAccent" : "TextPrimary");
            RouteSelectableButton.SetResourceReference(Control.ForegroundProperty, showLocal ? "TextPrimary" : "DesktopAccent");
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
            NavMessages.Visibility = MessageCenterPage.Available ? Visibility.Visible : Visibility.Collapsed;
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
            if (tag == "messages" && !MessageCenterPage.Available) return;
            if (tag == "miyoushe" && !MiyousheModules.AnyEnabled) return;
            if (tag == TrustPageKey && GetTrustModule() == null) return;
            if (tag == "routeupload") tag = "routeupdate";
            if (tag == BgiJsPageKey && !DesktopPlugins.IsModuleRunning(DesktopPlugins.BgiJsRepositoryId)) tag = "update";
            if (!_pages.ContainsKey(tag)) return;

            if (tag != "messages" && _activePage == "messages") MessageCenterView.SetActive(false);
            if (tag != "overview" && _activePage == "overview") OverviewView.OnPageDeactivated();
            if (tag != "miyoushe" && _activePage == "miyoushe") MiyousheModuleView.OnPageDeactivated();
            if (tag != TrustPageKey && _activePage == TrustPageKey) DetachTrustModule();
            if (tag != "datacenter" && _activePage == "datacenter") DataCenterView.OnPageDeactivated();
            if (tag != "feedback" && _activePage == "feedback") FeedbackView.OnPageDeactivated();
            if (tag != "settings" && _activePage == "settings") SettingsView.OnPageDeactivated();
            if (tag != "launch" && _activePage == "launch") LaunchView.SetTrustEntriesActive(false);
            if (tag != "update" && _activePage == "update") UpdateView.SetTrustEntriesActive(false);

            // ★ 离开控制台页必须先退全屏：全屏下导航已收纳，但自动化/热键仍可能
            //   触发切页——那样其它页面会在全屏窗口里铺开且没有返回入口。
            if (tag != "console")
            {
                try { ConsoleView.ExitFullScreenIfActive(); } catch { }
            }

            foreach (var kv in _pages)
                kv.Value.Visibility = kv.Key == tag ? Visibility.Visible : Visibility.Collapsed;

            _activePage = tag;
            UpdateSection.Visibility = tag is "update" or "routeupdate" or BgiJsPageKey ? Visibility.Visible : Visibility.Collapsed;
            UpdateRailHighlight();



            // ★ 离开含 RDP 空域的页面时，把导航从独立 HWND 浮层收回主窗口。
            //   否则中控台把 NavRail 挂在浮层里，切到别的页后它会继续浮在最上面，
            //   而且那条 16ms 的 BringToFront 同步也会一直跑。
            if (!PageNeedsOverlayNav() && _navDockedInOverlay)
            {
                try { RestoreNavRail(); } catch (Exception ex) { App.AppendErrorLog("RestoreNavRail on switch", ex); }
            }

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
                case "messages": MessageCenterView.SetActive(true); break;
                case "miyoushe": MiyousheModuleView.OnPageActivated(); break;
                case TrustPageKey: RefreshTrustModulePage(); break;
                case "datacenter": DataCenterView.OnPageActivated(accountId); break;
                case "launch":
                    LaunchView.SetTrustEntriesActive(true);
                    LaunchView.Activate(accountId);
                    break;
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
                "launch" => "overview",
                "routeupdate" or BgiJsPageKey => "update",
                _ => _activePage
            };
            foreach (var button in RailIcons.Children.OfType<Button>())
                System.Windows.Controls.Primitives.Selector.SetIsSelected(button, (string)button.Tag == section);
            System.Windows.Controls.Primitives.Selector.SetIsSelected(NavPluginRepository, section == "plugins");
            System.Windows.Controls.Primitives.Selector.SetIsSelected(NavFeedback, section == "feedback");
            System.Windows.Controls.Primitives.Selector.SetIsSelected(NavSettings, section == "settings");
            UpdateBgiTab.SetResourceReference(Control.ForegroundProperty, _activePage == "update" ? "DesktopAccent" : "TextPrimary");
            UpdateRouteTab.SetResourceReference(Control.ForegroundProperty, _activePage == "routeupdate" ? "DesktopAccent" : "TextPrimary");
            UpdateBgiJsTab.SetResourceReference(Control.ForegroundProperty, _activePage == BgiJsPageKey ? "DesktopAccent" : "TextPrimary");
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
        internal void NavigateToAccountActions(string accountId) => SetActivePage("launch", accountId);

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
