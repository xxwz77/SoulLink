using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    /// <summary>
    /// 中控台。结构分两层：
    ///   ① 配置页：左侧用户列表 + 右侧该用户的 RDP 参数
    ///   ② 画面页：每个用户一个，顶部标签卡切换
    /// 
    /// 关键设计：
    ///   · 打开页面**不自动连接**，用户点「打开画面」才接；
    ///   · 画面页控件常驻，切走只改 Visibility，不重建；
    ///   · 配置改动即时保存，但画面要重连才生效（会在界面提示）。
    /// </summary>
    public partial class ConsolePage : UserControl
    {
        private sealed class UserRow
        {
            public Account Account = new Account();
            public CaptureControls? Capture;
            public RdpConsole? Console;
            public Button? Chip;
            public TextBlock? ChipText;
            public TextBlock? ChipDot, ChipAlias;
            public CheckBox? OpenCheckBox;
        }

        private readonly List<UserRow> _rows = new List<UserRow>();
        private readonly HashSet<string> _sessionOperations = new(StringComparer.Ordinal);
        private readonly HashSet<UserRow> _manualReconnects = new();
        private UserRow? _editing;    // 配置页正在编辑的用户
        private UserRow? _viewing
        {
            get;
            set
            {
                if (ReferenceEquals(field, value)) return;
                field = value;
                if (_captureTick != null) RefreshCaptureToolbar();
                if (IsLoaded) RefreshLocalRdpInput();
            }
        }
        private bool _initialized;
        private bool _logoffInProgress;
        private bool _busyVisible;
        private string _busyMessage = "正在连接…";
        private OwnedOverlayWindow? _busyOverlayWindow;
        private Border? _busyOverlayContent;
        private TextBlock? _busyText;
        private Button? _busyReconnectButton;
        private Window? _rdpStateOwner;
        private bool _shieldPendingAfterBusy;
        private System.Windows.Threading.DispatcherTimer? _shieldWatch;
        private RdpConsole? _shieldWatchedConsole;
        private int _shieldWatchedGeneration = -1;
        private IntPtr _shieldWatchedHandle;
        private DateTime _lastShieldRecoveryLog = DateTime.MinValue;
        private UserRow? _shieldPendingNewTab;

        /// <summary>最近一次"用户点击接管"的时间，用于抑制紧随其后的焦点跟随。</summary>
        private DateTime _lastTakeoverAt = DateTime.MinValue;

        /// <summary>当前是否处于全屏模式。</summary>
        private volatile bool _isFullScreen;

        public MainWindow? MainWindowRef { get; set; }
        public event Action? AddRequested;

        public ConsolePage() : this(null) {}

        internal ConsolePage(IManualDevRdpProvider? provider,bool qa=false,IVerifiedNativeTabPresentation? verifiedNative=null)
        {
            InitializeComponent();
            WireNativeManualToolbar();
            WireRemoteViewportMask();
            _nativeTabProvider=provider;
            _verifiedNativePresentation = verifiedNative;
            if (!qa && verifiedNative == null) RefreshSoulLinkRdpModule();
            _manualDevRdp=new ManualDevRdpPanel(null,target=>
                (_normalDevRdpEnrollment!=null && ExactNativeTabTarget(target)!=null) || provider?.IsAvailableFor(target)==true);
            ManualDevRdpMount.Content=_manualDevRdp;
            if(qa){ConfigureMainQaView();return;}
            WireAccountSessionSlimControl();
            // Window/sidebar visibility changes affect only painting, never account-tab ownership.
            Loaded += (_, _) =>
            {
                DesktopPlugins.Changed -= RefreshFreeRdpModuleUi;
                DesktopPlugins.Changed += RefreshFreeRdpModuleUi;
                ManualAgentMode.Attached -= OnManualAgentAttached;
                ManualAgentMode.Attached += OnManualAgentAttached;
                ManualAgentMode.LocalDeliveryChanged -= OnLocalDeliveryChanged;
                ManualAgentMode.LocalDeliveryChanged += OnLocalDeliveryChanged;
                RefreshFreeRdpModuleUi();
            };
            Unloaded += (_, _) =>
            {
                DesktopPlugins.Changed -= RefreshFreeRdpModuleUi;
                ManualAgentMode.Attached -= OnManualAgentAttached;
                ManualAgentMode.LocalDeliveryChanged -= OnLocalDeliveryChanged;
            };

            // 全屏热键（均可在「RDP 通用设置」里改）。
            //
            // ★★ 3.2.4：必须有两条逃生通道 ★★
            //   实测：全屏后 F11 有概率被 RDP 控件抢走（RDP 自己的键盘处理
            //   在某些时刻会先于本机 LL 钩子），用户"进去了出不来"；
            //   而顶栏热区又要求窗口激活，两条通道同时失效。
            //   现在：
            //     · FullScreenHotkey（默认 F11）——进/出全屏
            //     · ExitFullScreenHotkey（默认留空）——额外退出全屏
            //     · 长按 Esc ——退出全屏和自由视角，短按 Esc 送到远端
            //   本机 LL 钩子在 RDP 子 HWND 持有焦点时仍可处理这些按键。
            // Keeping background transports alive must not subscribe the whole desktop
            // to low-level input while the overview or a different application is active.
            ViewPage.IsVisibleChanged += (_, _) => RefreshLocalRdpInput();

            // ★ 录制设置变更：勾上的账号立刻开始录，取消的停
            RecordingSettingsChanged -= OnRecordingSettingsChanged;
            _bufferRequests = ReadBufferRequests();
            RecordingSettingsChanged += OnRecordingSettingsChanged;
            ViewOps.IsVisibleChanged += (_, _) => RefreshCaptureToolbar();

            // ★ 3.2.8：保存请求看门狗（独立定时器，不依赖会话监控是否在跑）
            EnsureSaveRequestWatch();

            // ★ 连接遮罩必须跟着「画面视口」走，不是跟着整个页面走。
            //   原来固定 900x620、只在 ConsolePage.SizeChanged 时更新，
            //   切页/侧栏展开/窗口缩放时视口变了它不变，遮罩就和画面不重合
            //   （用户反馈：连接动画没有自适应窗口大小）。
            //   改成监听 ViewportHost 自身的 SizeChanged，并补一次首帧对齐。
            ViewportHost.SizeChanged += (_, __) =>
            {
                if (_changingFullScreenLayout) return;
                SyncBusyOverlaySize();
                SyncShieldSize();
                // 多画面要跟着重排；单画面只是重新铺满，不会触发远端分辨率协商
                // （协商由 RdpConsole 自己的防抖队列负责）。
                OnViewportResized();
            };
            ViewportScroll.ScrollChanged += (_, change) =>
            {
                if (change.HorizontalChange != 0 || change.VerticalChange != 0 ||
                    change.ViewportWidthChange != 0 || change.ViewportHeightChange != 0)
                    QueueRdpViewportClipSync();
            };
            Loaded += (_, __) => { EnsureShieldOverlayWindow(); EnsureShieldWatch(); };

            Loaded += AttachRdpWindowState;
            Unloaded += (_, __) =>
            {
                StopCaptureWatch();
                StopViewportAspectWatch();
                DetachRdpWindowState();
                EnsureFullScreenMenuWatch(false);
                _shieldWatch?.Stop();
                _shieldWatch = null;
                try { _deadChannelTimer?.Dispose(); _deadChannelTimer = null; } catch { }
            };
            Loaded += (_, __) => { SyncBusyOverlaySize(); SyncShieldSize(); };

            // ★ WindowsFormsHost 是独立 HWND，**不受 WPF Visibility 控制**：
            //   本页被切走（Collapsed）时，RDP 控件仍会浮在最上层，
            //   盖住启动台/设置等其他页面的内容（用户实测"RDP 覆盖别的界面"）。
            //   所以切走时主动把控件从视觉树摘下来，切回来再挂上。
            IsVisibleChanged += (_, __) =>
            {
                try
                {
                    if (IsVisible)
                    {

                        // ★ 恢复必须与隐藏**完全对称**。
                        //   原来这里加了 "if (_viewing?.Console != null && IsConnected)" 的前置条件，
                        //   而隐藏那侧是无条件的 —— 只要还原时 _viewing 恰好为空
                        //   （最小化/还原、注销后重开都会出现），就永远不恢复，
                        //   表现为"画面全空，必须切页再回来才好"。
                        //   现在无条件走恢复路径，具体谁能显示由 ApplyLayout 按 IsConnected 决定。
                        SetHiddenForPageSwitch(false);
                        _viewing?.Console?.OnShown();

                        // ★ 页面重新可见时必须**显式**恢复当前画面的前台资格。
                        //
                        //   原来这里只恢复了 RDP 原生窗口的显示，没管 _activeState：
                        //   切页/关弹窗后 Console 变回可见，可 _activeState 还停在 1，
                        //   于是 HotkeyArmed=False，按侧键全被拒绝
                        //   （热键日志表现为"事件到了却丢弃"）。
                        //
                        //   前台资格的唯一权威是这里：只有 ConsolePage 知道
                        //   "当前该由哪一行接管输入"（_viewing）。
                        try
                        {
                            InputTrace.Write("PAGE_VISIBLE", "页面重新可见 → 恢复当前画面前台资格："
                                + (_viewing?.Account.Caption ?? "null"));
                            _viewing?.Console?.SetForegroundActive(true);
                        }
                        catch (Exception ex) { Debug("恢复前台资格失败：" + ex.Message); }
                    }
                    else
                    {
                        // ★ 切走时必须显式隐藏 RDP 的原生 HWND（见 SetHiddenForPageSwitch）。
                        //   只改 WPF Visibility 不够：WindowsFormsHost 是独立窗口，
                        //   会继续浮在最上层盖住导航和其它页面（用户实测过）。
                        //   注意这里**不**摘控件、不 Dispose —— ActiveX 与连接全程保留。
                        Debug("页面不可见 → 隐藏 RDP 原生窗口（pageHidden）");
                        SetHiddenForPageSwitch(true);
                        _busyOverlayWindow?.HideForOwnerState();
                        SetShieldReleased(false);
                    }
                }
                catch { }
            };
            Loaded += (_, __) => Activate();

            double sens = App.Config.Settings.LookSensitivity > 0
                ? App.Config.Settings.LookSensitivity
                : AppSettings.DefaultLookSensitivity;
            if (SensSlider != null)
            {
                // ★ 必须先屏蔽 ValueChanged 再赋值：
                //   工具栏浮层里的 SensSlider 和「RDP 通用设置」共用同一个设置项，
                //   构造时直接赋值会触发 SensSlider_ValueChanged，
                //   它无脑 ConfigStore.Save(...) —— 结果用户保存的灵敏度在下次启动时被覆盖。
                //   （实测：写入 9.5 → 重启后变成 1/4）
                _suppressSensSave = true;
                SensSlider.Value = Math.Min(12, Math.Max(1, sens));
                if (SensText != null) SensText.Text = sens.ToString("0.0") + "x";
                _suppressSensSave = false;
            }
            if (HotkeyBtn != null)
            {
                HotkeyBtn.SetSpec(HotkeySpec.ParseRdpHotkey(App.Config.Settings.LockHotkey, "Ctrl+Alt+Q")
                    ?? HotkeySpec.Parse("Ctrl+Alt+Q"));
                HotkeyBtn.Recorded += OnHotkeyRecorded;
            }
        }

        private void AttachRdpWindowState(object sender, RoutedEventArgs e)
        {
            var owner = Window.GetWindow(this);
            if (owner == null || ReferenceEquals(owner, _rdpStateOwner)) return;
            DetachRdpWindowState();
            _rdpStateOwner = owner;
            owner.Activated += OnRdpOwnerActivated;
            owner.Deactivated += OnRdpOwnerDeactivated;
            owner.LocationChanged += OnRdpOwnerBoundsChanged;
            owner.SizeChanged += OnRdpOwnerBoundsChanged;
            FullScreenHotkeysChanged += OnFullScreenHotkeysChanged;
            owner.StateChanged += OnRdpWindowStateChanged;
            Microsoft.Win32.SystemEvents.SessionSwitch += OnRdpSessionSwitch;
            RefreshLocalRdpInput();
        }

        private void DetachRdpWindowState()
        {
            if (_rdpStateOwner is not { } owner) return;
            _rdpStateOwner = null;
            owner.Activated -= OnRdpOwnerActivated;
            owner.Deactivated -= OnRdpOwnerDeactivated;
            owner.LocationChanged -= OnRdpOwnerBoundsChanged;
            owner.SizeChanged -= OnRdpOwnerBoundsChanged;
            FullScreenHotkeysChanged -= OnFullScreenHotkeysChanged;
            ReleaseLocalRdpInput();
            owner.StateChanged -= OnRdpWindowStateChanged;
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnRdpSessionSwitch;
        }

        private void OnRdpOwnerBoundsChanged(object? sender, EventArgs e)
        {
            if (!_changingFullScreenLayout) UpdateShield();
        }

        private void OnRdpOwnerDeactivated(object? sender, EventArgs e)
        {
            ReleaseLocalRdpInput();
            EnsureFullScreenMenuWatch(false);
            _busyOverlayWindow?.HideForOwnerState();
            SetShieldReleased(false);
            _viewing?.Console?.ReleasePointerForRearm("主窗口失去焦点");
            UpdateShield();
        }

        private void OnRdpOwnerActivated(object? sender, EventArgs e)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(sender, _rdpStateOwner) || _rdpStateOwner?.IsActive != true) return;
                if (_isFullScreen && IsVisible) EnsureFullScreenMenuWatch(true);
                RearmFullScreenHooks();
                if (_busyVisible) SetBusyVisible(true);
                UpdateShield();
            });
        }

        private void OnRdpWindowStateChanged(object? sender, EventArgs e)
        {
            RefreshLocalRdpInput();
            if (_changingFullScreenLayout || _rdpStateOwner == null) return;
            RefreshCaptureToolbar();
            if (_rdpStateOwner.WindowState == WindowState.Minimized)
            {
                CancelRdpEscape();
                foreach (var tile in _tiles) tile.Console?.SetNativeVisible(false);
                return;
            }

            QueueRdpViewportRestore();
        }

        private void OnRdpSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) QueueRdpViewportRestore();
        }

        private void QueueRdpViewportRestore()
        {
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_rdpStateOwner is not { IsVisible: true, WindowState: not WindowState.Minimized }
                    || _pageHidden || !ViewPage.IsVisible) return;
                SyncNativeVisibility();
                foreach (var tile in _tiles)
                    if (tile.Chrome.IsVisible && tile.Console is { UsesFreeRdp: true } console) console.OnShown();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 让连接遮罩严格铺满画面视口。
        /// Popup 的内容不会自动跟随 PlacementTarget 伸缩，必须手动同步宽高，
        /// 否则遮罩会比画面小一圈或大一圈（用户反馈：没有自适应窗口大小）。
        /// </summary>
        private void EnsureBusyOverlayWindow()
        {
            if (_busyOverlayWindow != null) return;
            var owner = Window.GetWindow(this);
            if (owner == null) return;
            _busyText = new TextBlock
            {
                Text = "正在连接…", FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                LineHeight = 20, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = UiBrush.Get("TextSecondary")
            };
            _busyReconnectButton = new Button
            {
                Content = "重新连接", Visibility = Visibility.Collapsed,
                Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(22,8,22,8),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,18,0,0)
            };
            _busyReconnectButton.Click += BtnBusyReconnect_Click;
            var panel = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 460
            };
            panel.Children.Add(_busyText);
            panel.Children.Add(new ProgressBar
            {
                IsIndeterminate = true, Width = 180, Height = 3, Margin = new Thickness(0,10,0,0),
                Foreground = UiBrush.Get("CyanBrush"), Background = UiBrush.Get("TextPrimary", 0x22),
                BorderThickness = new Thickness(0)
            });
            panel.Children.Add(_busyReconnectButton);
            _busyOverlayContent = new Border { Background = UiBrush.Get("DialogSurface", 0xF2), Child = panel };
            _busyOverlayWindow = new OwnedOverlayWindow(owner, OverlayAnchor, _busyOverlayContent, "连接动画", allowInactiveOwner: true);
        }

        private void SyncBusyOverlaySize()
        {
            if (UseInlineConnectionStatus || _busyOverlayWindow?.IsRequested != true) return;
            try
            {
                double w = ViewportHost.ActualWidth;
                double h = ViewportHost.ActualHeight;
                if (w <= 0 || h <= 0) return;

                if (_busyOverlayContent != null)
                {
                    _busyOverlayContent.Width = w;
                    _busyOverlayContent.Height = h;
                }
                if (_busyOverlayWindow?.IsRequested == true)
                    _busyOverlayWindow.UpdateOverlaySize(w, h);
            }
            catch { }
        }

        // ── 保护层（点击画面才把键鼠交给 RDP）──────────────────────────────

        private void ShieldTrace(string stage, UserRow? row = null)
        {
            if (!RdpConsole.VerboseLog) return;
            try
            {
                var console = row?.Console ?? _viewing?.Console;
                var owner = Window.GetWindow(this);
                string text = "stage=" + stage
                    + " user=" + (row?.Account.Caption ?? _viewing?.Account.Caption ?? "-")
                    + " setting=" + App.Config.Settings.RdpCaptureOnClick
                    + " connected=" + (console?.IsConnected == true)
                    + " mounted=" + (console != null && _tiles.Any(t => ReferenceEquals(t.Console, console)))
                    + " released=" + _shieldReleased
                    + " pending=" + _shieldPendingAfterBusy
                    + " busy=" + _busyVisible
                    + " view=" + ViewPage.Visibility
                    + " pageVisible=" + IsVisible
                    + " ownerActive=" + (owner?.IsActive == true)
                    + " anchor=" + ViewportHost.ActualWidth.ToString("0") + "x" + ViewportHost.ActualHeight.ToString("0")
                    + " locked=" + (console?.ShieldLocked == true)
                    + " enforced=" + (console?.ShieldEnforced == true);
                ApplicationLog.Write("shield-trace", text);
            }
            catch { }
        }

        // ── 页面生命周期：切走 / 切回 ──────────────────────────────
        //
        // ★★ 为什么需要这个：★★
        //   保护层看门狗是 150ms 定时器（每秒 6.7 次），原本只在页面
        //   Loaded 时启动、Unloaded 时停止。但本页在 SetActivePage 里
        //   只切 Visibility，**永远不会触发 Unloaded** ——
        //   于是切到「在线会话」等其他页面后，它继续以 150ms 空转，
        //   每秒六七次唤醒线程池，是空闲 CPU 的主要来源之一
        //   （实测未连任何 RDP 时本进程仍有 25% 单核）。
        //
        //   RDP 画面看不见的时候，保护层检查毫无意义，直接停掉即可。

        private sealed record BufferRequest(ModuleMessaging.RdpTarget Address, int Fps, int Quality, int KeepSeconds);
        private Dictionary<string, BufferRequest> _bufferRequests = new(StringComparer.Ordinal);

        private static Dictionary<string, BufferRequest> ReadBufferRequests()
        {
            var settings = App.Config.Settings;
            var requests = new Dictionary<string, BufferRequest>(StringComparer.Ordinal);
            foreach (string id in settings.RecordAccountIds ?? [])
                if (WebServer.MessagingScreenshotAccount(id) is { } account)
                    requests[id] = new(ModuleMessaging.RdpTarget.From(account),
                        settings.RecordFps, settings.RecordQuality, settings.RecordKeepSeconds);
            return requests;
        }

        public static void NotifyRecordingSettingsChanged() => RecordingSettingsChanged?.Invoke();
        private static event Action? RecordingSettingsChanged;

        private void OnRecordingSettingsChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(OnRecordingSettingsChanged);
                return;
            }

            // 常规 RDP 设置的保存也会通知这里。只处理发生变化的缓存，不触及长录制。
            var previous = _bufferRequests;
            _bufferRequests = ReadBufferRequests();
            foreach (string id in previous.Keys.Union(_bufferRequests.Keys))
            {
                previous.TryGetValue(id, out var before);
                _bufferRequests.TryGetValue(id, out var now);
                if (before == now || WebServer.MessagingScreenshotAccount(id) is not { } account ||
                    ModuleMessaging.RdpTarget.From(account) != (now ?? before)!.Address) continue;
                _ = ChangeRecordingBufferAsync(account, now != null);
            }
            RefreshCaptureToolbar();
        }

        private Task TryStartRecordingAsync(Account account) => ChangeRecordingBufferAsync(account, true);

        private async Task ChangeRecordingBufferAsync(Account account, bool enabled)
        {
            try
            {
                if (!Dispatcher.CheckAccess())
                {
                    await Dispatcher.InvokeAsync(() => ChangeRecordingBufferAsync(account, enabled)).Task.Unwrap();
                    return;
                }
                if (!ReferenceEquals(WebServer.MessagingScreenshotAccount(account.Id), account) ||
                    (App.Config.Settings.RecordAccountIds?.Contains(account.Id) == true) != enabled) return;
                var result = await DesktopRecording.SetBufferAsync(account, enabled, RdpSessionOperation.DesktopExitToken);
                if (!result.Ok) LogBus.Warn("录屏缓存更新失败", account.Caption + " · " + result.Message);
                else LogBus.Info(enabled ? "录屏缓存已启用" : "录屏缓存已关闭", account.Caption);
            }
            catch (Exception ex) { LogBus.Error("录屏缓存更新异常", ex.Message); }
        }

        /// <summary>
        /// 调试/测试用：如果程序目录下存在 capture\save-request.txt，
        /// 就把所有勾选账号的录制缓冲立即保存到磁盘，然后删除该文件。
        ///
        /// ★ 为什么需要它：保存操作必须经由 RelayClient（进程内注册表），
        ///   外部进程拿不到那个静态表，所以只能让主程序自己执行。
        ///   控制台按钮只保存当前会话，此调试入口保留批量保存行为。
        /// </summary>
        private void PollSaveRequest()
        {
            try
            {
                string root = System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? ".", "capture");
                string req = System.IO.Path.Combine(root, "save-request.txt");
                if (!System.IO.File.Exists(req)) return;
                LogBus.Error("PollSaveRequest 命中", "文件=" + req);   // 用 Error 级别确保不被打断
                try { System.IO.File.Delete(req); } catch { }

                LogBus.Info("收到保存请求", "开始保存已勾选账号的录制缓冲");

                // ★ 不能遍历 _tiles：那只是"打开过画面"的账号，
                //   后台投送的账号（只建通道不建画面）不在里面，会漏掉。
                //   直接按配置里的勾选列表驱动。
                var ids = App.Config.Settings.RecordAccountIds ?? new System.Collections.Generic.List<string>();
                LogBus.Info("保存范围", "共 " + ids.Count + " 个账号");
                foreach (string id in ids)
                {
                    var acc = App.Config.Accounts.FirstOrDefault(a => a.Id == id);
                    if (acc == null) { LogBus.Warn("保存跳过", "账号不存在：" + id); continue; }
                    _ = SaveRecordingAsync(acc);
                }
            }
            catch { }
        }

        /// <summary>把某账号的内存缓冲保存到磁盘。</summary>
        private async Task SaveRecordingAsync(Account account)
        {
            try
            {
                var result = await DesktopRecording.SaveReplayAsync(account, RdpSessionOperation.DesktopExitToken);
                if (result.Ok) LogBus.Ok("缓冲已保存", account.Caption + " · " + result.Directory);
                else LogBus.Error("保存失败", account.Caption + " · " + result.Message);
            }
            catch (Exception ex) { LogBus.Error("保存异常", ex.Message); }
        }

        /// <summary>
        /// 调试/测试用：如果程序目录下存在 capture\save-request.txt，
        /// 就把所有勾选账号的录制缓冲立即保存到磁盘，然后删除该文件。
        ///
        /// ★ 为什么需要它：保存操作必须经由 RelayClient（进程内静态注册表），
        ///   外部进程拿不到，所以只能让主程序自己执行。
        /// ★ 用独立定时器驱动，不挂在会话监控上 ——
        ///   会话监控在投送完成后可能停摆，导致钩子不触发（实测踩过）。
        /// </summary>
        private System.Windows.Threading.DispatcherTimer? _saveReqWatch;

        private void EnsureSaveRequestWatch()
        {
            if (_saveReqWatch != null) return;
            _saveReqWatch = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(2) };
            _saveReqWatch.Tick += (_, __) => PollSaveRequest();
            _saveReqWatch.Start();
        }

        /// <summary>切到本页：恢复看门狗。</summary>
        public void OnPageActivated()
        {
            // Reuse the existing picture. Merely navigating must not initiate a login.
            if (_generalSettingsInSidebar && _viewing == null && _idleTarget is { } current &&
                _openedIds.Contains(current.Account.Id) && AccountScope.IsAllowed(current.Account))
            {
                if (_nativeTabs.TryGetValue(current.Account.Id, out var tab) && OwnsNativeTab(tab))
                    ActivateNativeTab(current);
                else if (current.Console is { IsConnected: true })
                {
                    ConfigPage.Visibility = Visibility.Collapsed;
                    ViewPage.Visibility = ViewOps.Visibility = Visibility.Visible;
                    SetFocus(current, "resume-picture");
                    SyncNativeVisibility();
                    RenderTabs();
                }
            }
            RefreshLocalRdpInput();
            ConsoleTrustEntries.SetActive(true);
            RefreshRemoteViewportMask();
            StartViewportAspectWatch();
            StartCaptureWatch();
            try
            {
                EnsureShieldWatch();
                if (_shieldWatch != null && !_isFullScreen && IsVisible) _shieldWatch.Start();
                RefreshFreeRdpAdaptersOnActivation();

                // ★ 切回本页时刷新设置面板：网页端的 /api/settings 会直接改
                //   App.Config.Settings，而控件不重读就停在旧值（见 Reload 的注释）。
                if (!_generalSettingsInSidebar && GeneralSettingsPanel.IsVisible)
                    GeneralSettingsPanel.Reload();
            }
            catch { }
        }

        /// <summary>切走本页：暂停看门狗（画面不可见时检查没有意义）。</summary>
        public void OnPageDeactivated()
        {
            ReleaseLocalRdpInput();
            ConsoleTrustEntries.SetActive(false);
            StopCaptureWatch();
            StopViewportAspectWatch();
            try
            {
                CancelRdpEscape();
                _viewing?.Console?.SetForegroundActive(false);
                _shieldWatch?.Stop();
                // 全屏菜单定时器同理：只有本页可见时才需要
                EnsureFullScreenMenuWatch(false);
            }
            catch { }
        }

        private void EnsureShieldWatch()
        {
            if (_shieldWatch != null) return;
            _shieldWatch = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(150) };
            _shieldWatch.Tick += (_, __) =>
            {
                try
                {
                    // A verified native picture deliberately has no legacy tile.
                    // Refresh its own indicator before the legacy no-console exit.
                    if(RefreshNativeManualIndicator())
                    {
                        _shieldWatchedConsole=null;
                        _shieldWatchedGeneration=-1;
                        _shieldWatchedHandle=IntPtr.Zero;
                        return;
                    }
                    var console = _viewing?.Console;
                    if (console == null || !ViewPage.IsVisible || !IsVisible)
                    {
                        _shieldWatchedConsole = null;
                        _shieldWatchedGeneration = -1;
                        _shieldWatchedHandle = IntPtr.Zero;
                        return;
                    }

                    bool connected = console.IsConnected;
                    IntPtr nativeHandle = console.NativeViewportHandle;
                    bool nativeReady = nativeHandle != IntPtr.Zero
                        && _tiles.Any(t => ReferenceEquals(t.Console, console) && t.Chrome.Visibility == Visibility.Visible)
                        && console.IsVisible;
                    bool canReceiveInput = connected || nativeReady;
                    if (canReceiveInput && (!ReferenceEquals(_shieldWatchedConsole, console)
                        || _shieldWatchedGeneration != console.ConnectionGeneration
                        || _shieldWatchedHandle != nativeHandle))
                    {
                        // ★★ 判断顺序很关键：先比对，再更新快照 ★★
                        bool hadIdentity = ReferenceEquals(_shieldWatchedConsole, console);
                        bool generationChanged = _shieldWatchedGeneration != console.ConnectionGeneration;
                        bool handleChanged = _shieldWatchedHandle != nativeHandle;

                        _shieldWatchedConsole = console;
                        _shieldWatchedGeneration = console.ConnectionGeneration;
                        _shieldWatchedHandle = nativeHandle;

                        // ★★ 用户已接管时，单纯的 A/B 切换画面不该重新上锁 ★★
                        //
                        //   事故（用户实测）：解锁后点 B 切焦点，立刻又被锁回。
                        //   原因：这里的"身份"用 _viewing?.Console 判定，
                        //   而切焦点必然改 _viewing → 身份"变了" → 无条件重新上锁。
                        //
                        //   真正需要重新保护的只有两种情况：
                        //     · 重连（ConnectionGeneration 变）
                        //     · 原生句柄变了（ActiveX 重建）
                        //   单纯换焦点不算，用户已经在操作了。
                        bool mustReprotect = !hadIdentity || generationChanged || handleChanged;

                        if (mustReprotect && ShouldLockVisibleTiles(Window.GetWindow(this)))
                        {
                            SetShieldReleased(false);
                            console.ReleasePointerForRearm();
                            Debug(hadIdentity ? "检测到 RDP 原生画面变化 → 立即重新保护" : "检测到当前 RDP 原生画面 → 自动保护");
                            UpdateShield();
                        }
                    }

                    // 鼠标离开画布 / 窗口失活 → 重新上锁（全屏时不锁）。
                    var owner = Window.GetWindow(this);
                    // WPF can still report IsActive after a game takes the foreground.
                    // Revoke the old native capture even for fullscreen and direct input.
                    if (!console.UsesFreeRdp && !_changingFullScreenLayout &&
                        (console.IsLooking || _shieldReleased || _inputShownTaken) &&
                        (owner?.IsActive != true || !console.OwnsForegroundWindow))
                    {
                        CancelRdpEscape();
                        console.ReleasePointerForRearm("前台已切换，撤销远控接管");
                        RearmShield(force: true);
                    }
                    else if (!_isFullScreen && App.Config.Settings.RdpCaptureOnClick && _shieldReleased && ShouldRelockByPointer(owner))
                    {
                        Debug("鼠标离开画布或窗口失活 → 重新上锁");
                        RearmShield(force: true);
                    }

                    // 只有解锁态才跟随 RDP 焦点（锁定态焦点会残留原处）。
                    if (_shieldReleased && !IsShieldLockedNow()) FollowRdpFocus();

                    // 每个可见格子的原生窗口都要自检，包括未取得焦点的格子。
                    bool want = ShouldLockVisibleTiles(owner);
                    if (!_isFullScreen && !_changingFullScreenLayout && ApplyShieldToAllTiles(want) && want
                        && (DateTime.UtcNow - _lastShieldRecoveryLog).TotalSeconds > 5)
                    {
                        _lastShieldRecoveryLog = DateTime.UtcNow;
                        Debug("保护层看门狗恢复锁定（无需切页）");
                    }
                    RefreshInputIndicator();
                }
                catch (Exception ex) { App.AppendErrorLog("保护层看门狗", ex); }
            };
            if (IsVisible) _shieldWatch.Start();
        }

        private void RecreateShieldAfterConsoleDisposal()
        {
            // 销毁 ActiveX 后重置已移除画面的观察状态，剩余画面立即按当前布局同步。
            _shieldWatchedConsole = null;
            _shieldWatchedGeneration = -1;
            _shieldWatchedHandle = IntPtr.Zero;
            _shieldPendingNewTab = null;
            _shieldPendingAfterBusy = false;
            SetShieldReleased(false);
            UpdateShield();
        }

        // ★ 保护层不再有原生浮层窗口。
        //
        //   历史：半透明浮层 = 分层窗口(WS_EX_LAYERED)，压到 mstscax 的
        //   DirectComposition 表面上会把那块区域踢出硬件合成 → 整块黑屏。
        //   现在改为禁用 RDP 宿主窗口（见 RdpConsole.LockShield），
        //   不新建任何窗口，也就不会再黑屏，也不碰 0x119 的高风险组合。
        private void EnsureShieldOverlayWindow()
        {
            // 保留方法名是为了不动其它调用点；这里不再创建任何东西。
            UpdateShield();
        }

        /// <summary>
        /// 键鼠接管指示灯。
        /// ★ 只反映"当前是否已接管"，不再弹一次性文字：
        ///   原来用 TextBlock 显示消息，会被后续状态直接覆盖，反而看不出当前状态。
        /// </summary>
        private void UpdateInputIndicator(bool taken, bool locked = false)
        {
            try
            {
                // 三态：
                //   已接管（taken）      → 亮青
                //   锁定中（locked）     → 琥珀『点击画面接管』
                //   未连接/不可用        → 灰『未接管』
                if (InputLabel != null)
                    InputLabel.Text = taken ? "已接管" : (locked ? "点击画面接管" : "未接管");
                if (InputDot != null)
                {
                    InputDot.Visibility = locked && !taken ? Visibility.Collapsed : Visibility.Visible;
                    InputDot.Fill = taken
                        ? UiBrush.Get("MintBrush")   // 亮青 = 已接管
                        : (locked
                            ? UiBrush.Get("AmberBrush") // 琥珀 = 等待点击接管
                            : UiBrush.Get("TextSecondary")); // 灰 = 未接管
                }
                if (InputIndicator != null)
                {
                    InputIndicator.Background = taken
                        ? UiBrush.Get("MintBrush", 0x2E)
                        : UiBrush.Get("TextPrimary", 0x14);
                    InputIndicator.BorderBrush = taken
                        ? UiBrush.Get("MintBrush", 0x77)
                        : UiBrush.Get("TextPrimary", 0x28);
                }
            }
            catch { }
        }

        /// <summary>
        /// 刷新键鼠接管指示灯。
        /// ★ 单独入口，不依赖 UpdateShield 是否被调用：
        ///   原来只在 UpdateShield 里更新，而它有多条提前 return 的路径，
        ///   导致指示灯亮起后再也不熄灭（用户实测）。
        /// </summary>
        private void RefreshInputIndicator()
        {
            try
            {
                if(RefreshNativeManualIndicator())return;
                var console = _viewing?.Console;
                bool connected = console?.IsConnected == true;
                var win = Window.GetWindow(this);
                bool pageVisible = win != null && win.IsVisible
                                   && win.WindowState != WindowState.Minimized
                                   && ViewPage.IsVisible
                                   && ConfigPage.Visibility != Visibility.Visible;

                // ★ 读**真实**锁定态，不再自己按 _shieldReleased 推一遍。
                //
                //   原实现用 needShield = ... && !_shieldReleased 反推，
                //   于是锁定态永远显示"未接管"，用户根本看不出保护层在工作
                //   （实测：解锁后也一直显示未接管）。
                bool locked = pageVisible && IsShieldLockedNow();
                bool armed = locked && !_shieldReleased;

                bool taken = connected && pageVisible && !armed && console?.HasLiveInput == true;
                if (_inputShownTaken != taken)
                {
                    _inputShownTaken = taken;
                    string reason = taken ? "远程画面已取得焦点" : !connected ? "连接已断开" :
                        !pageVisible ? "画面已隐藏" : armed ? "保护层已锁定" :
                        win?.IsActive != true || console?.OwnsForegroundWindow != true ? "前台已切换" : "画面失去键鼠焦点";
                    ApplicationLog.Write("rdp-debug", $"键鼠{(taken ? "已接管" : "已释放")} · 会话 {console?.CurrentSessionId} · {reason}");
                }
                UpdateInputIndicator(taken, armed);
            }
            catch { }
        }

        /// <summary>
        /// 修改保护层锁存状态的唯一入口。
        /// ★ 所有"重新上锁 / 解锁"都必须走这里，否则指示灯会和实际状态脱节。
        /// </summary>
        private void SetShieldReleased(bool released,
            [System.Runtime.CompilerServices.CallerMemberName] string from = "")
        {
            if (RdpConsole.VerboseLog && _shieldReleased != released)
                Debug("锁存 " + (_shieldReleased ? "已接管" : "锁定") + " → "
                      + (released ? "已接管" : "锁定") + "  caller=" + from);
            _shieldReleased = released;
            RefreshInputIndicator();
        }

        /// <summary>保护层是否已被用户点掉（离开视口或切页后重置）。</summary>
        private bool _shieldReleased;
        private bool _inputShownTaken;

        private bool ShouldLockVisibleTiles(Window? owner)
            => !_isFullScreen
               && App.Config.Settings.RdpCaptureOnClick
               && _viewing?.Console?.IsLooking != true
               && !_shieldReleased
               && !_pageHidden
               && ViewPage.IsVisible
               && ConfigPage.Visibility != Visibility.Visible
               && owner is { IsVisible: true, WindowState: not WindowState.Minimized };

        /// <summary>
        /// 同步保护层状态：锁定全部可见画面（禁用其 RDP 宿主窗口）。
        ///
        /// ★ 保护层现在是"禁用 RDP 原生宿主窗口"，不是半透明浮层：
        ///   浮层是分层窗口，压在 mstscax 的 DirectComposition 表面上会让
        ///   那块区域退出硬件合成 → 整块黑（2026-11-19 定论）。
        /// ★ 全屏时不启用保护层（用户全屏就是为了打游戏）。
        /// </summary>
        private void UpdateShield()
        {
            try
            {
                bool want = ShouldLockVisibleTiles(Window.GetWindow(this));
                ApplyShieldToAllTiles(want);
                RefreshInputIndicator();
                ShieldTrace(want ? "lock" : "unlock", _viewing);
            }
            catch (Exception ex) { App.AppendErrorLog("UpdateShield", ex); }
        }

        /// <summary>
        /// 把锁定态应用到所有应当被保护的画面。
        ///
        /// ★ 只处理"当前真正显示着 RDP"的格子：未连接/折叠的没有可交互画面，
        ///   锁它没有意义，还会在它们连上时留下"一上来就被禁用"的怪状态。
        /// </summary>
        private bool ApplyShieldToAllTiles(bool want)
        {
            bool changed = false;
            foreach (var t in _tiles)
            {
                var c = t.Console;
                try
                {
                    bool locked = c.ShieldLocked;
                    bool shouldLock = want && t.Chrome.IsVisible && !c.IsLooking && (locked || c.IsConnected);
                    if (shouldLock == locked) c.EnsureShieldEnforced();
                    else if (shouldLock) c.LockShield("UpdateShield");
                    else c.UnlockShield("UpdateShield", restoreFocus: false);
                    changed |= locked != c.ShieldLocked;
                }
                catch (Exception ex) { App.AppendErrorLog("ApplyShieldToAllTiles", ex); }
            }

            // ★ 锁定态变化后必须重画边框，否则保护层框不会出现/消失。
            //   原来这里没有这一步，用户看到的是"锁着但没有框"。
            if (changed) UpdateTileChrome();
            return changed;
        }

        /// <summary>当前是否处于锁定态（任一格子锁着即算）。</summary>
        private bool IsShieldLockedNow()
        {
            try { return _tiles.Any(t => t.Console?.ShieldLocked == true); }
            catch { return false; }
        }

        /// <summary>
        /// 解锁态下，把焦点切到"真正持有键盘焦点的那个 RDP 画面"。
        ///
        /// ★ 解锁后宿主窗口恢复启用，点击会被 RDP 吞掉，WPF 收不到 MouseLeftButtonUp，
        ///   只能靠系统焦点状态反推用户点了哪一格。
        /// </summary>
        private void FollowRdpFocus()
        {
            try
            {
                if (CurrentLayoutMode == ConsoleLayoutMode.Single) return;
                // 用户刚点完，那一拍系统焦点可能还没沉降，跟随会把焦点拉回去。
                if (DateTime.UtcNow - _lastTakeoverAt < TimeSpan.FromMilliseconds(600)) return;

                Tile? owner = null;
                foreach (var t in _tiles)
                {
                    if (t.Console?.HasKeyboardFocus == true) { owner = t; break; }
                }
                if (owner == null) return;
                if (ReferenceEquals(owner, _focusTile)) return;

                SetFocusFromShield(owner);
                Debug("跟随 RDP 焦点 → " + owner.Row.Account.Caption);
            }
            catch { }
        }

        /// <summary>
        /// 解锁态下是否该重新上锁：鼠标移出画布，或主窗口不在前台。
        /// ★ 用画布矩形而不是单格：多画面在格子间移动不该重新上锁。
        /// </summary>
        private bool ShouldRelockByPointer(Window? win)
        {
            try
            {
                if (win == null) return true;
                if (!win.IsActive) return true;
                if (win.WindowState == WindowState.Minimized) return true;

                var rect = CanvasScreenRect();
                if (rect == null) return true;

                var cursor = System.Windows.Forms.Cursor.Position;
                bool inside = cursor.X >= rect.Value.left && cursor.X < rect.Value.left + rect.Value.width
                           && cursor.Y >= rect.Value.top && cursor.Y < rect.Value.top + rect.Value.height;
                return !inside;
            }
            catch { return false; }
        }


        private void SyncShieldSize()
        {
            // 保护层没有浮层窗口了，不需要同步几何；保留空方法避免动调用点。
        }

        /// <summary>当前鼠标位置落在哪个格子（多画面用）。</summary>
        private Tile? HitTestTileUnderMouse()
        {
            try
            {
                var p = System.Windows.Forms.Control.MousePosition;
                foreach (var t in _tiles)
                {
                    if (t.Chrome.Visibility != Visibility.Visible) continue;
                    if (t.Chrome.ActualWidth < 1 || t.Chrome.ActualHeight < 1) continue;
                    var tl = t.Chrome.PointToScreen(new Point(0, 0));
                    var br = t.Chrome.PointToScreen(new Point(t.Chrome.ActualWidth, t.Chrome.ActualHeight));
                    if (p.X >= tl.X && p.X <= br.X && p.Y >= tl.Y && p.Y <= br.Y) return t;
                }
            }
            catch { }
            return null;
        }

        /// <summary>保护层里选中焦点：只切焦点、不改布局、不重新上锁。</summary>
        private void SetFocusFromShield(Tile tile)
        {
            if (ReferenceEquals(_focusTile, tile)) return;
            _focusTile = tile;
            _viewing = tile.Row;
            foreach (var t in _tiles)
                t.Console.SetForegroundActive(ReferenceEquals(t, tile));
            UpdateTileChrome();
            RenderTabs();
            Debug("保护层点击 → 焦点切到 " + tile.Row.Account.Caption);
        }

        /// <summary>用户点击保护层：撤掉它，把键鼠交给 RDP。</summary>
        private void ShieldOverlay_MouseDown(object sender, MouseButtonEventArgs e)
        {
            // 只接收按下，不解锁。保护层继续截获 Up，首次点击不透传到远端。
            e.Handled = true;
        }

        private void ShieldOverlay_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_shieldReleased) { e.Handled = true; return; }
            e.Handled = true;

            // ★ 多画面时，这一下点击既要"解锁"，也要"选中点到的那个画面"。
            //   否则用户点第二格，焦点还停在第一格，键鼠会投错账号。
            //   这次点击已被保护层完整消费，不会透传到远端 RDP。
            if (CurrentLayoutMode != ConsoleLayoutMode.Single)
            {
                var hit = HitTestTileUnderMouse();
                if (hit != null) SetFocusFromShield(hit);
            }

            if (_viewing is { } row) EnterTakeover(row);
            Debug("保护层已解除（完整消费首次 Down/Up 后解锁）");
        }

        /// <summary>
        /// RDP 加入视觉树后，必须等一次布局再显示保护层。
        /// ConnectAsync 返回时 Console 尚未挂载，此时 UpdateShield 没有可见锚点；
        /// 第二个及后续用户又不会重走首次页面 Loaded，必须在这里显式刷新。
        /// </summary>
        private void RefreshShieldAfterLayout(UserRow row)
        {
            if (!ReferenceEquals(row, _viewing)) return;
            UpdateShield();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(row, _viewing)) return;
                if (!_tiles.Any(t => ReferenceEquals(t.Row, row))) return;
                UpdateShield();
                SyncShieldSize();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>光标离开视口、失活或切页后统一回到锁定态。</summary>
        private void RearmShield(bool force = false)
        {
            if (!force && !_shieldReleased) return;
            SetShieldReleased(false);
            UpdateShield();
        }

        public void Activate()
        {
            if (!_initialized && !_generalSettingsInSidebar) ShowGeneralSettings();
            if (_generalSettingsInSidebar) _choosingConnections = false;
            RebuildUserList();
            RenderTabs();
            _initialized = true;
            UpdateLayoutUi();
            ApplyLayout();
            SyncBusyOverlaySize();

            if (!_autoConnectTried)
            {
                _autoConnectTried = true;
                // ★ 后台执行，绝不 await：开机自启时界面必须立即可操作。
                //   上次卡死的教训：任何会话查询/连接上的同步等待都会冻住 UI。
                // ★ 只保留会话监控这一条投送路径。
                //   原来的 AutoConnectAsync 会和监控同时投送，导致同一会话出现
                //   多个 --relay 代理（实测会话 4 出现 2~3 个），互相争用输入。
                //   监控已经覆盖"启动即连接 + 晚登录账号"两种场景，无需旧路径。
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
                if (!A3TabGraphicsDiagnostic.IsRenderedCpuTest)
#endif
                    StartSessionWatch();

            }

            // ★ Broker 服务被安装 / 更新后，立刻重置投送状态并重试。
            //
            //   用户实测：「安装服务后没有自动更新并启用投送」。
            //   原因：安装器把服务换成新版后，中控台完全不知道；
            //   那些账号早被记进 _deployHandled（之前投送"成功"过），
            //   于是每轮扫描都跳过，必须重启程序才会重投。
            BrokerProtocol.ServiceUpdated += OnBrokerServiceUpdated;
        }

        /// <summary>Broker 服务更新后：清投送记录 + 清版本缓存 + 立刻重扫。</summary>
        private void OnBrokerServiceUpdated()
        {
            try
            {
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        Debug("Broker 服务已更新 → 重置投送状态并重新投送");

                        // ① 清掉"已投送"记录与稳定期计时，让每个账号重新走一遍投送
                        _deployHandled.Clear();
                        _sessionSeen.Clear();

                        // ② 让旧代理连接失效（它们指向的是旧服务的登记表）
                        //
                        //   ★★ 这里**绝对不能**再调 SetForegroundActive(false)。★★
                        //
                        //   实测（input-trace，2026-11-20 03:12）：
                        //     03:12:16 broker STOPPED（用户更新了服务）
                        //     03:12:23 SET_ACTIVE active=False 调用方=<OnBrokerServiceUpdated>b__90_0
                        //     03:12:38 HOTKEY_DENY 原因=HotkeyArmed=False IsConnected=True
                        //   之后每次按侧键都被拒，直到用户手动切了一次画面
                        //   （03:19:19 ARMED False → True 由 ShowViewPageAsync 恢复）才好。
                        //
                        //   原因：SetForegroundActive 是**双职责**的 ——
                        //   它既停键鼠注入（_activeState），又会关掉 HotkeyArmed、
                        //   释放捕获、卸载钩子。而这里真正想要的只是"旧连接失效"，
                        //   前台资格与代理连接无关，不该被牵连。
                        //
                        //   改用 StopInputAsync()：它只处置通道、递增 generation，
                        //   完全不碰 _activeState / HotkeyArmed / 捕获状态。
                        foreach (var t in _tiles)
                        {
                            if (!RdpConsole.UsesLocalSession(t.Row.Account)) continue;
                            try { t.Console?.InvalidateAgentConnection(); } catch { }
                        }

                        // ③ 立刻扫一次，不等下一个 2 秒 tick
                        await ScanAndDeployAsync();
                    }
                    catch (Exception ex) { App.AppendErrorLog("OnBrokerServiceUpdated", ex); }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch { }
        }

        private bool _autoConnectTried;

        // ── 会话监控：配置里的账号一出现就投送通道 ──────────────────────────

        private System.Windows.Threading.DispatcherTimer? _sessionWatch;
        /// <summary>已经投送过（或正在等待）的账号 Id，避免重复触发。</summary>
        private readonly HashSet<string> _deployHandled = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>P0-B：独立于会话监控的「死通道收割」定时器（TickHub）。</summary>
        private IDisposable? _deadChannelTimer;

        /// <summary>
        /// 启动会话监控：每隔几秒查一次在线会话，
        /// 命中「在自动连接列表里、且尚未投送」的账号就发起投送。
        /// 这样不依赖启动瞬间的快照 —— 账号晚一点登录也能被接上。
        /// </summary>
        private void StartSessionWatch()
        {
            try
            {
                if (_sessionWatch != null) return;
                _sessionWatch = new System.Windows.Threading.DispatcherTimer
                {
                    // ★ 从 2 秒放宽到 5 秒。
                    //   每跳都要 query user + 枚举命名管道；后者在第三方软件
                    //   泄漏管道时（实测 2.9 万个）单次就要几百毫秒，
                    //   2 秒一跳会把主线程占满（实测 166% 单核、界面卡死）。
                    //   配合 3 秒稳定期，会话出现后约 8 秒投送出通道，
                    //   对挂机场景无感。
                    Interval = TimeSpan.FromSeconds(5)
                };
                int tickCount = 0;
                _sessionWatch.Tick += async (_, __) =>
                {
                    tickCount++;
                    try
                    {
                        await ScanAndDeployAsync();
                        PollSaveRequest();      // ★ 3.2.8 调试钩子：capture\save-request.txt
                        if (tickCount % 6 == 1) Debug("会话监控 tick#" + tickCount + " 完成");
                    }
                    catch (Exception ex) { Debug("会话监控 tick#" + tickCount + " 异常：" + ex.Message); }
                };
                _sessionWatch.Start();
                StartDeadChannelReaper();
                Debug("会话监控已启动（每 5 秒扫描，命中后等 " +
                      RdpConsole.SessionSettleSeconds + " 秒稳定再投送）");
            }
            catch (Exception ex) { Debug("启动会话监控失败：" + ex.Message); }
        }

        /// <summary>
        /// P0-B（2026-11-24）：独立「死通道收割」定时器。
        ///
        /// ★ 为什么独立：会话监控在投送完成后可能停摆（本文件 :520 早已承认），
        ///   而「已投送但代理死了 → 重投」是自愈路径，绝不能跟着它一起停。
        /// ★ 判据：RelayClient.FindLiveBySession(sessionId) == null ——
        ///   IsConnected 为 false，或 Broker 投送的 AgentPid 进程已不存在/会话不符。
        ///   比旧的 DiscoverLiveAgentSessions（只判「会话里有同名进程」）更准：
        ///   换文件时旧 agent 已死、新 agent 已起，旧判据会误判「活着」而跳过。
        /// ★ 检测到死通道 → 清 _deployHandled/_sessionSeen → 下一拍 ScanAndDeployAsync 重投。
        /// ★ 走 TickHub.RegisterBackground（性能约束：不新建 DispatcherTimer），O(账号数) 纯读。
        /// </summary>
        private void StartDeadChannelReaper()
        {
            if (_deadChannelTimer != null) return;
            try
            {
                _deadChannelTimer = TickHub.RegisterBackground("ConsoleDeadChannelReaper", 10, () =>
                {
                    try
                    {
                        // ★ 集合（_deployHandled/_rows/_sessionSeen）都在 UI 线程读写，
                        //   后台回调不能直接碰，必须 marshal 回 UI 线程。
                        if (Dispatcher.HasShutdownStarted) return;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            try { ReapDeadChannels(); }
                            catch { /* 收割失败不影响下一拍 */ }
                        }));
                    }
                    catch { /* 收割失败不影响下一拍 */ }
                });
            }
            catch (Exception ex) { App.AppendErrorLog("StartDeadChannelReaper", ex); }
        }

        /// <summary>收割死通道：清掉「已处理但通道已死」的标记，让下轮扫描重投。</summary>
        private void ReapDeadChannels()
        {
            try
            {
                if (AgentSync.InstallingComponents || RdpSessionOperation.IsDesktopExiting || ManualAgentMode.Enabled) return;
                foreach (var row in _rows)
                {
                    if (App.Config.Settings.AutoConnectAccountIds?.Contains(row.Account.Id) == true ||
                        !RdpConsole.CanDeliverLocalAgent(row.Account) || !AccountScope.IsAllowed(row.Account) ||
                        CommandBlocksAutoRdp(row.Account.Id) || row.Console?.InjectEnabled == false) continue;
                    _ = RepairExistingChannelAsync(row.Account, App.Config.Settings.DeliveryMode);
                }
                if (_deployHandled.Count == 0) return;
                var dead = new List<string>();
                foreach (var handledId in _deployHandled)
                {
                    // 找到该账号当前会话号
                    UserRow? hit = null;
                    foreach (var r0 in _rows)
                        if (string.Equals(r0.Account.Id, handledId, StringComparison.Ordinal)) { hit = r0; break; }
                    if (hit == null || !RdpConsole.UsesLocalSession(hit.Account)) continue;

                    int sid = hit.Console?.CurrentSessionId ?? 0;
                    if (sid <= 0) { dead.Add(handledId); continue; }

                    // 该会话没有「真的活着」的通道（IsConnected + AgentPid 存活）→ 判死
                    if (RelayClient.ReadyFor(hit.Account, sid) == null)
                        dead.Add(handledId);
                }

                if (dead.Count > 0)
                {
                    foreach (var d in dead)
                    {
                        _deployHandled.Remove(d);
                        _sessionSeen.Remove(d);
                    }
                    Debug("P0-B 死通道收割：检测到 " + dead.Count + " 个账号的注入代理已失效 → 清除标记，准备重投");
                    // 已在 UI 线程：直接触发一次扫描（不等下一个 5 秒 tick）。fire-and-forget，不 await。
                    _ = ScanAndDeployAsync();
                }
            }
            catch { /* 静默 */ }
        }

        /// <summary>
        /// 会话首次被看到的时间（账号 Id → 该会话号的起始时刻）。
        /// 用途：只有"同一个会话号连续在线满 SessionSettleSeconds 秒"才投送通道。
        /// 会话号变了（重新登录）就重新计时。
        /// </summary>
        private readonly Dictionary<string, (int sessionId, DateTime since)> _sessionSeen
            = new Dictionary<string, (int, DateTime)>(StringComparer.Ordinal);

        /// <summary>已经主动发起过 RDP 登录的账号（每账号只试一次，避免反复重连）。</summary>
        private readonly HashSet<string> _loginRequested = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>自动连接串行闸门：切画面是全局操作，必须一个个来。</summary>
        private readonly System.Threading.SemaphoreSlim _autoConnectGate
            = new System.Threading.SemaphoreSlim(1, 1);

        /// <summary>手动模式提示只记一次，避免每轮扫描刷日志。</summary>
        private bool _manualModeNoticeShown;

        private void OnManualAgentAttached(int sessionId, RelayClient relay)
        {
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (!ManualAgentMode.Enabled || sessionId != relay.SessionId || relay.AccountId == null) return;
                    var row = _rows.Find(candidate => candidate.Account.Id == relay.AccountId &&
                        RdpConsole.UsesLocalSession(candidate.Account));
                    if (row == null) return;
                    if (row.Console == null) InitializeConsole(row);
                    await row.Console!.AttachManualRelayAsync(row.Account, relay);
                }
                catch (Exception error) { App.AppendErrorLog("AttachManualAgent", error); }
            });
        }

        private void OnLocalDeliveryChanged()
        {
            if (Dispatcher.HasShutdownStarted) return;
            long revision = ManualAgentMode.LocalDeliveryRevision;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (revision != ManualAgentMode.LocalDeliveryRevision) return;
                _deployHandled.Clear();
                _sessionSeen.Clear();
                _loginRequested.Clear();
                foreach (var row in _rows)
                    if (RdpConsole.UsesLocalSession(row.Account)) row.Console?.InvalidateAgentConnection();
                _ = ScanAndDeployAsync();
            });
        }

        private readonly HashSet<string> _repairingChannels = new(StringComparer.Ordinal);

        private async Task RepairExistingChannelAsync(Account account, AgentDeliveryMode mode)
        {
            if (!_repairingChannels.Add(account.Id)) return;
            long revision = ManualAgentMode.LocalDeliveryRevision;
            try
            {
                await Task.Run(async () =>
                {
                    int id = AgentDeliveryChannels.RepairSession(account, mode);
                    if (id <= 0 || RelayClient.ReadyFor(account, id) != null) return;
                    var login = WtsSessionQuery.ReadIdentity(id)?.LogonTime;
                    bool Current() => !RdpSessionOperation.IsDesktopExiting && !AgentSync.InstallingComponents &&
                        App.Config.Settings.DeliveryMode == mode && ManualAgentMode.LocalDeliveryRevision == revision &&
                        App.Config.Accounts.Contains(account) && AccountScope.IsAllowed(account) &&
                        login > 0 && WtsSessionQuery.ReadIdentity(id)?.LogonTime == login;
                    if (Current() && await RestoreSessionAgentAsync(account, id, Current).ConfigureAwait(false))
                        LogBus.Ok("已恢复代理命令通道", $"会话 {id} · {mode}");
                });
            }
            catch (Exception error) { App.AppendErrorLog("RepairExistingChannel", error); }
            finally { _repairingChannels.Remove(account.Id); }
        }

        internal async Task<bool> RestoreSessionAgentAsync(Account account, int sessionId, Func<bool> authorized)
        {
            if (!authorized() || Dispatcher.HasShutdownStarted) return false;
            var console = await Dispatcher.InvokeAsync(() =>
            {
                var row = _rows.Find(item => ReferenceEquals(item.Account, account));
                if (row == null || !authorized() || ManualAgentMode.Enabled || CommandBlocksAutoRdp(account.Id)
                    || !RdpConsole.CanDeliverLocalAgent(account)) return null;
                if (row.Console == null) InitializeConsole(row);
                return row.Console;
            });
            return console != null && authorized() &&
                await console.StartInputBySessionAsync(authorized, sessionId).ConfigureAwait(false);
        }

        private async Task ScanAndDeployAsync()
        {
            try
            {
                if (RdpSessionOperation.IsDesktopExiting || AgentSync.InstallingComponents) return;
                // ★★ 手动代理模式下绝不自动投送。★★
                //
                //   用户实测：「关闭手动后好像没恢复自动」。
                //   反过来查才发现这条路径**从来没有检查过这个开关** ——
                //   ManualAgentMode.Enabled 只在 App 启动时用过一次，
                //   所以手动模式下照样会自动投送，把用户的手动代理顶掉。
                //
                //   注意：这里直接 return 不等于"什么都不做"，
                //   手动模式自己的等待逻辑在 ManualAgentMode 里，与本方法互不影响。
                if (ManualAgentMode.Enabled)
                {
                    if (!_manualModeNoticeShown)
                    {
                        _manualModeNoticeShown = true;
                        Debug("手动代理模式已开启 → 跳过自动投送");

                        // ★ 关键：进入手动模式时清空"已处理"记录。
                        //   否则手动期间代理被停掉，切回自动后这些账号仍在
                        //   _deployHandled 里，会被永远跳过 ——
                        //   表现为「切回自动后完全没有投送日志」（用户实测）。
                        //   同时清掉稳定期计时，让切回自动后重新走"等满稳定期"的流程。
                        _deployHandled.Clear();
                        _sessionSeen.Clear();
                        Debug("手动代理模式：已清空投送记录，切回自动后会重新投送");
                    }
                    await ManualAgentMode.StartForOnlineAccountsAsync();
                    return;
                }

                if (_manualModeNoticeShown)
                {
                    // 刚从手动模式切回自动：再清一次，确保没有残留
                    _manualModeNoticeShown = false;
                    _deployHandled.Clear();
                    _sessionSeen.Clear();
                    Debug("已退出手动代理模式 → 清空投送记录，恢复自动投送");
                }

                // ★★ 已投送但代理已经死了 → 必须重投。★★
                //
                //   用户实测：02:10:28 两条"通道投送成功"，之后代理进程消失、
                //   relay 管道也没了，但日志再没有任何投送记录 ——
                //   因为 _deployHandled 里记着"已处理"，监控从此永久跳过。
                //
                //   标记只代表"曾经发起过"，不代表"现在还有效"。
                //   这里每轮扫一遍仍标记为已处理的账号，确认代理还活着；
                //   死了就把标记清掉，让它重新走投送流程。
                // ★ 2026-11-24 P0-B：死代理检测改由**独立 TickHub 定时器**驱动（ReapDeadChannels），
                //   不再挂在会话监控里。会话监控在投送完成后可能停摆（本文件 :520 早已承认），
                //   而「已投送但代理死了 → 重投」是 P0 自愈路径，绝不能跟着它一起停。
                //   判据也从「会话里有同名进程」（DiscoverLiveAgentSessions）升级为
                //   「RelayClient.IsConnected + AgentPid 进程存活」（RelayClient.FindLiveBySession）。

                var ids = App.Config.Settings.AutoConnectAccountIds;
                if (ids == null || ids.Count == 0) return;
                long deliveryRevision = ManualAgentMode.LocalDeliveryRevision;
                bool CanAutoDeliver(UserRow row) => !RdpSessionOperation.IsDesktopExiting &&
                    deliveryRevision == ManualAgentMode.LocalDeliveryRevision &&
                    !ManualAgentMode.Enabled && AccountScope.IsAllowed(row.Account) && RdpConsole.CanDeliverLocalAgent(row.Account) &&
                    App.Config.Accounts.Contains(row.Account) && !CommandBlocksAutoRdp(row.Account.Id) &&
                    App.Config.Settings.AutoConnectAccountIds?.Contains(row.Account.Id) == true;
                var localRows = ids.Select(id => _rows.Find(row => string.Equals(row.Account.Id, id, StringComparison.Ordinal)
                    && RdpConsole.CanDeliverLocalAgent(row.Account))).OfType<UserRow>().ToList();
                if (localRows.Count == 0) return;

                // ★ 先查会话，用最新状态决定"要不要继续盯着"。
                //   原来在查会话之前就用 _deployHandled 过滤掉了已投送的账号，
                //   导致"A2 连上过一次、之后掉线"时监控直接跳过它，
                //   永远不再重连（用户实测：A3 拉起成功、A2 一直 Disc）。
                var sessionsNow = await SessionService.QueryAsync().ConfigureAwait(true);

                // ★★ 只看本进程的通道，不再枚举系统命名管道。★★
                //
                //   原来的 DiscoverChannelSessions() 遍历系统全部管道（实测 3.5 万个，
                //   单次 6.5 秒），目的是"任一版本已为该会话投送过就不重复投送"。
                //
                //   但投送目标全部来自本进程的 AutoConnectAccountIds 配置，
                //   根本不会出现"别的版本管了同一个会话"的情况（用户已确认）。
                //   而这个"活着"的判断自己的注册表就够 —— RelayClient 在
                //   投送成功时 Register、断开时 Unregister，O(1) 就能答。
                var watching = new List<(UserRow row, string caption)>();
                foreach (var hit in localRows)
                {
                    if (!CanAutoDeliver(hit)) continue;
                    string id = hit.Account.Id;
                    var cur = SessionService.Find(sessionsNow, hit.Account.UserName);

                    // 会话掉了（无会话 / Disc）→ 无论是否投送过，都要重新盯着
                    bool alive = cur != null && cur.Id > 0
                                 && !string.Equals(cur.State, "Disc", StringComparison.OrdinalIgnoreCase);
                    if (!alive)
                    {
                        _deployHandled.Remove(id);   // 允许重新投送
                        _sessionSeen.Remove(id);
                        watching.Add((hit, hit.Account.Caption));
                        continue;
                    }

                    // 任一版本已为该会话投送过，就不重复创建代理。
                    if (cur != null && cur.Id > 0 &&
                        RelayClient.ReadyFor(hit.Account, cur.Id) != null)
                    { _deployHandled.Add(id); continue; }
                    if (_deployHandled.Contains(id) && _sessionSeen.TryGetValue(id, out var seen) &&
                        seen.sessionId == cur?.Id) continue;
                    _deployHandled.Remove(id);
                    watching.Add((hit, hit.Account.Caption));
                }
                // 清理已从配置移除的账号的计时
                var stale = new List<string>();
                foreach (var k in _sessionSeen.Keys)
                    if (!ids.Contains(k)) stale.Add(k);
                foreach (var k in stale) _sessionSeen.Remove(k);

                if (watching.Count == 0) return;

                var sessions = await SessionService.QueryAsync().ConfigureAwait(true);
                var now = DateTime.UtcNow;

                foreach (var (row, caption) in watching)
                {
                    if (!CanAutoDeliver(row)) continue;
                    var s = SessionService.Find(sessions, row.Account.UserName);
                    // ★ 没有会话 **或** 会话是断开（Disc）状态 → 都要主动连接。
                    //   Disc 只是"用户还登录着但没连"，RDP 连上即可恢复桌面；
                    //   只处理"完全没会话"会漏掉绝大多数挂机场景（用户实测：
                    //   账号一直显示"断开"，程序从不去拉起）。
                    bool needConnect = s == null || s.Id <= 0
                                       || string.Equals(s.State, "Disc", StringComparison.OrdinalIgnoreCase);
                    if (needConnect)
                    {
                        // Agent delivery and native preview have separate clocks.
                        // A missing agent/session must not report native startup skipped.
                        if (App.StartupRdp.PausedForDevUpdate || !RdpBackendPolicy.UsesLegacy(row.Account) ||
                            App.LoginSequence is { Waiting: true }) continue;
                        if (_sessionSeen.Remove(row.Account.Id))
                            Debug("会话监控：「" + caption + "」会话不可用，计时清零");

                        // 每个账号只主动登录一次，避免反复重连把会话搅乱
                        if (_loginRequested.Add(row.Account.Id))
                        {
                            Debug("会话监控：「" + caption + "」会话不可用（"
                                  + (s == null ? "无会话" : s.State) + "），主动发起 RDP 连接");
                            _ = Task.Run(async () =>
                            {
                                // ★ 串行化：切画面是全局操作，多个账号同时切会互相打断。
                                await _autoConnectGate.WaitAsync();
                                try
                                {
                                    // ★ 必须先切到这个账号的画面才能连接。
                                    //   实测：后台账号的 Console 不在 ViewportHost 里，
                                    //   WindowsFormsHost 没有父窗口，ActiveX 创建失败
                                    //   （错误：无法创建 RDP 控件）。
                                    //   所以自动连接必须串行：切页 → 连接 → 下一个。
                                    int sid = s?.Id ?? 0;
                                    // ★ 必须在 UI 线程上跑（切画面、建控件），
                                    //   并且要**真正等它完成**再取结果写日志。
                                    //   原来写成 InvokeAsync(async () => ...)，那是 async void：
                                    //   InvokeAsync 立刻返回，ok/msg 还没赋值就打了日志，
                                    //   于是出现 "自动连接失败：A2 → " 后面空着（用户反馈）。
                                    var (ok, msg) = await Dispatcher
                                        .InvokeAsync(async () =>
                                        {
                                            bool Allowed() => CanAutoDeliver(row) && RdpBackendPolicy.UsesLegacy(row.Account);
                                            if (Allowed())
                                            {
                                                await App.StartupRdp.WaitForTurnAsync(RdpSessionOperation.DesktopExitToken);
                                                if (row.Console is { IsConnected: true } or { IsRdpConnecting: true })
                                                    return (false, "已有连接或正在连接。");
                                            }
                                            if (Allowed()) LogRdpIntent(row.Account, "session-monitor", "submitted");
                                            return await ConnectOnUiAsync(row, Allowed);
                                        })
                                        .Task.Unwrap();

                                    Debug(ok ? ("自动连接成功：" + caption + "（会话 " + sid + "）")
                                             : ("自动连接失败：" + caption + " → " + msg));

                                    if (ok)
                                    {
                                        _openedIds.Add(row.Account.Id);
                                        _deployHandled.Remove(row.Account.Id);

                                        //   通道建好后按设置决定是否开始录制。
                                        await TryStartRecordingAsync(row.Account).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        _loginRequested.Remove(row.Account.Id);
                                    }
                                    await Dispatcher.InvokeAsync(RenderTabs);
                                }
                                catch (Exception ex) { Debug("自动登录异常：" + caption + " → " + ex.Message); }
                                finally { _autoConnectGate.Release(); }
                            });
                        }
                        continue;
                    }

                    if (s == null) continue;
                    // 会话号变化 → 重新计时
                    if (!_sessionSeen.TryGetValue(row.Account.Id, out var rec) || rec.sessionId != s.Id)
                    {
                        _sessionSeen[row.Account.Id] = (s.Id, now);
                        Debug("会话监控：「" + caption + "」会话 " + s.Id + " 上线，开始计时（需满 "
                              + RdpConsole.SessionSettleSeconds + " 秒）");
                        continue;
                    }

                    int onlineSec = (int)(now - rec.since).TotalSeconds;
                    if (onlineSec < RdpConsole.SessionSettleSeconds)
                    {
                        // 还没满稳定期，继续等
                        continue;
                    }

                    // ★ 已满稳定期 → 投送
                    _deployHandled.Add(row.Account.Id);
                    Debug("会话监控：「" + caption + "」已在线 " + onlineSec + " 秒，开始投送通道");

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (!CanAutoDeliver(row)) return;
                            if (row.Console == null)
                                await Dispatcher.InvokeAsync(() =>
                                {
                                    if (CanAutoDeliver(row) && row.Console == null) InitializeConsole(row);
                                });
                            if (!CanAutoDeliver(row)) return;
                            InputTrace.Write("SCAN_SETACTIVE", "监控投送前置为后台：" + caption
                                + " 会话=" + row.Console?.CurrentSessionId
                                + " 当前_viewing=" + (_viewing?.Account.Caption ?? "null")
                                + " 是否同一行=" + ReferenceEquals(row, _viewing));
                            // ★ 同上：只降级"不是当前画面"的那个。
                            if (!ReferenceEquals(row, _viewing))
                                row.Console?.SetForegroundActive(false);

                            var console = await Dispatcher.InvokeAsync(() => row.Console);
                            if (console == null) return;

                            bool ok = await console.StartInputBySessionAsync(() => CanAutoDeliver(row), s.Id).ConfigureAwait(false);
                            if (!ok) await Dispatcher.InvokeAsync(() =>
                            {
                                _deployHandled.Remove(row.Account.Id);
                                _sessionSeen.Remove(row.Account.Id);
                            });
                            Debug(ok ? "会话监控：通道投送成功 " + caption
                                     : "会话监控：通道未确认 " + caption);

                            // ★★ 3.2.8：这是**会话监控自动投送**的主路径。
                            //   启动、重连、代理重投全走这里，是录制触发最该挂的位置。
                            if (ok) await TryStartRecordingAsync(row.Account).ConfigureAwait(false);

                            await Dispatcher.InvokeAsync(RenderTabs);
                        }
                        catch (Exception ex)
                        {
                            Debug("会话监控投送异常：" + ex.Message);
                            _deployHandled.Remove(row.Account.Id);   // 允许下轮重试
                            _sessionSeen.Remove(row.Account.Id);
                        }
                    });
                }
            }
            catch (Exception ex) { Debug("会话扫描异常：" + ex.Message); }
        }

        /// <summary>
        /// 在 UI 线程上完成"切画面 → 连接"，返回 (是否连上, 失败原因)。
        /// ★ 切画面与创建 RDP 控件都必须在 UI 线程执行。
        /// </summary>
        private async Task<(bool ok, string reason)> ConnectOnUiAsync(UserRow row, Func<bool>? authorize = null,
            RdpSessionOperation.Session? expectedSession = null)
        {
            try
            {
                if (!RdpSessionOperation.IsAuthorized(authorize)) return (false, "会话授权已变更。");
                return await ShowViewPageAsync(row, authorize, expectedSession);
            }
            catch (Exception ex) { return (false, "异常：" + ex.Message); }
        }

        // ── 标签卡 ───────────────────────────────────────────────────────────

        /// <summary>已经打开过画面的用户（用户要求：打开之后才出现标签卡）。</summary>
        private readonly HashSet<string> _openedIds = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>多选：被勾选的用户（可以批量打开画面）。</summary>
        private readonly HashSet<string> _checkedIds = new HashSet<string>(StringComparer.Ordinal);

        private Button? _configChip;
        private Button? _selectedChip;

        private void RenderTabs()
        {
            ShowSelectedNativeViewport();
            RefreshRemoteViewportMask();
            RefreshViewLogoffAffordance();
            RefreshFreeRdpViewOps();

            // The shell lists every in-scope account without creating a remote session.
            SyncIdleCanvas();
            // 顺序跟随画面流式布局的顺序，保证"标签顺序 == 双列里的顺序"。
            var order = App.Config.Settings.RdpViewOrder;
            var opened = _rows.Where(r => _generalSettingsInSidebar || _openedIds.Contains(r.Account.Id)).ToList();
            opened.Sort((a, b) =>
            {
                int ia = order.IndexOf(a.Account.Id);
                int ib = order.IndexOf(b.Account.Id);
                if (ia < 0) ia = int.MaxValue;
                if (ib < 0) ib = int.MaxValue;
                return ia == ib ? _rows.IndexOf(a).CompareTo(_rows.IndexOf(b)) : ia.CompareTo(ib);
            });

            if (_configChip == null)
            {
                _configChip = MakeChip(_generalSettingsInSidebar ? "概览" : "用户配置", null);
                ConfigChipHost.Content = _configChip;
            }
            var chips = new List<Button>(opened.Count);
            Button selectedChip = _configChip;
            foreach (var row in opened)
            {
                var caption = _generalSettingsInSidebar && !string.IsNullOrWhiteSpace(row.Account.UserName)
                    ? row.Account.UserName : row.Account.Caption;
                var chip = row.Chip ??= MakeChip(caption, row);
                row.ChipText!.Text = caption;
                string alias = row.Account.Caption;
                if (row.ChipAlias is { } subtitle)
                {
                    subtitle.Text = alias;
                    subtitle.Visibility = string.IsNullOrWhiteSpace(alias) || string.Equals(caption, alias, StringComparison.OrdinalIgnoreCase)
                        ? Visibility.Collapsed : Visibility.Visible;
                }
                bool unopened = _generalSettingsInSidebar && !_openedIds.Contains(row.Account.Id);
                string identity = row.ChipAlias?.Visibility == Visibility.Visible ? $"{caption} · {alias}" : caption;
                chip.ToolTip = unopened ? $"{identity} · 未打开" : identity;
                AutomationProperties.SetName(chip, (string)chip.ToolTip);
                var dot = row.ChipDot!;
                dot.Text = unopened ? "+" : "\u25CF";
                dot.FontSize = unopened ? 15 : 7;
                if (!RefreshNativePictureHeader(row))
                    dot.SetResourceReference(TextBlock.ForegroundProperty,
                        row.Console?.IsConnected == true ? "MintBrush" : "TextSecondary");
                chips.Add(chip);
                if (ReferenceEquals(_viewing ?? _idleTarget, row)) selectedChip = chip;
            }

            UpdateChipAppearance(_configChip, !_generalSettingsInSidebar && ReferenceEquals(_configChip, selectedChip));
            TabScroll.Visibility = chips.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            var focusedChip = Keyboard.FocusedElement as Button;
            for (int i = TabBar.Children.Count - 1; i >= 0; i--)
            {
                if (!chips.Contains((Button)TabBar.Children[i])) TabBar.Children.RemoveAt(i);
            }
            for (int i = 0; i < chips.Count; i++)
            {
                var chip = chips[i];
                UpdateChipAppearance(chip, ReferenceEquals(chip, selectedChip));
                if (i < TabBar.Children.Count && ReferenceEquals(TabBar.Children[i], chip)) continue;
                TabBar.Children.Remove(chip);
                TabBar.Children.Insert(i, chip);
            }
            if (focusedChip != null && chips.Contains(focusedChip) && !focusedChip.IsKeyboardFocused)
                focusedChip.Focus();

            if (!ReferenceEquals(_selectedChip, selectedChip))
            {
                _selectedChip = selectedChip;
                if (TabBar.Children.Contains(selectedChip)) QueueTabIntoView(selectedChip);
            }
        }

        private void QueueTabIntoView(Button chip)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (chip.IsVisible && TabBar.Children.Contains(chip) &&
                    (ReferenceEquals(_selectedChip, chip) || chip.IsKeyboardFocusWithin))
                    chip.BringIntoView();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void TabScroll_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (e.NewFocus is Button chip && TabBar.Children.Contains(chip)) QueueTabIntoView(chip);
        }

        private void TabScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ViewportWidthChange == 0) return;
            var chip = Keyboard.FocusedElement is Button focused && TabBar.Children.Contains(focused) ? focused : _selectedChip;
            if (chip != null && TabBar.Children.Contains(chip)) QueueTabIntoView(chip);
        }

        private void TabScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var target = Math.Clamp(TabScroll.HorizontalOffset - e.Delta * 0.4, 0, TabScroll.ScrollableWidth);
            if (Math.Abs(target - TabScroll.HorizontalOffset) < 0.1) return;
            TabScroll.ScrollToHorizontalOffset(target);
            e.Handled = true;
        }

        private void TabScroll_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None || Keyboard.FocusedElement is not Button chip) return;
            int index = TabBar.Children.IndexOf(chip);
            if (index < 0) return;
            int next = e.Key switch
            {
                Key.Left => index - 1,
                Key.Right => index + 1,
                Key.Home => 0,
                Key.End => TabBar.Children.Count - 1,
                _ => TabBar.Children.Count
            };
            if (next >= 0 && next < TabBar.Children.Count)
                e.Handled = TabBar.Children[next].Focus();
            else if (e.Key == Key.Left && _configChip != null)
                e.Handled = _configChip.Focus();
        }

        private void UpdateChipAppearance(Button chip, bool selected)
        {
            if (_generalSettingsInSidebar)
            {
                if (selected) chip.SetResourceReference(BackgroundProperty, "DesktopSelection");
                else chip.Background = Brushes.Transparent;
                chip.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                chip.BorderBrush = Brushes.Transparent;
                chip.SetResourceReference(ForegroundProperty, selected ? "DesktopAccent" : "TextSecondary");
                AutomationProperties.SetItemStatus(chip, selected ? "当前页签" : string.Empty);
                return;
            }
            chip.Background = selected ? UiBrush.Get("DesktopAccent", 0x2E) : UiBrush.Get("TextPrimary", 0x12);
            chip.BorderBrush = selected ? UiBrush.Get("DesktopAccent", 0x77) : UiBrush.Get("TextPrimary", 0x1C);
            chip.Foreground = UiBrush.Get(selected ? "TextPrimary" : "TextSecondary");
            AutomationProperties.SetItemStatus(chip, selected ? "当前页签" : string.Empty);
        }

        private Button MakeChip(string text, UserRow? row)
        {
            var chip = new Button
            {
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(11, 6, 11, 6),
                Margin = new Thickness(0, 0, 6, 0),
            };
            AutomationProperties.SetName(chip, text);

            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (_generalSettingsInSidebar)
            {
                chip.Style = (Style)FindResource("DesktopButton");
                chip.Padding = new Thickness(9, 4, 9, 4);
                chip.Height = 32;
                chip.BorderThickness = new Thickness(0);
                chip.Margin = new Thickness(0, 0, 3, 0);
                if (row == null)
                    sp.Children.Add(new TextBlock { FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        Text = "\uE72B", Margin = new Thickness(0,0,8,0), VerticalAlignment = VerticalAlignment.Center });
            }
            if (row != null)
            {
                var dot = new TextBlock
                {
                    Text = "\u25CF",
                    FontSize = 7,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                sp.Children.Add(dot);
                row.ChipDot = dot;
            }

            var label = new TextBlock
            {
                Text = text,
                FontSize = _generalSettingsInSidebar ? 12.5 : 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (_generalSettingsInSidebar)
            {
                label.FontWeight = FontWeights.SemiBold;
                label.MaxWidth = 120;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
            }
            sp.Children.Add(label);
            if (_generalSettingsInSidebar && row != null)
            {
                row.ChipAlias = new TextBlock { Margin = new Thickness(7, 0, 0, 0), FontSize = 13,
                    MaxWidth = 110, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(row.ChipAlias);
            }
            chip.Content = sp;

            chip.Click += (_, __) =>
            {
                if (row == null)
                {
                    if (_generalSettingsInSidebar && MainWindowRef != null) MainWindowRef.NavigateTo("overview");
                    else ShowConfigPage();
                }
                else if (_generalSettingsInSidebar && IdleScreen.IsVisible && !_openedIds.Contains(row.Account.Id))
                {
                    _idleTarget = row;
                    RenderTabs();
                }
                else if(HasNativeTab(row) || row.Account.RdpBackend==RdpClientBackend.SoulLink &&
                    row.Console is not {IsConnected:true} and not {IsRdpConnecting:true})
                    _ = OpenManualViewAsync(row);
                else if(row.Account.RdpBackend==RdpClientBackend.SoulLink && row.Console?.IsConnected==true)
                {
                    // Focusing an existing legacy view is not a new legacy connection.
                    ConfigPage.Visibility=Visibility.Collapsed;
                    ViewPage.Visibility=Visibility.Visible;
                    ViewOps.Visibility=Visibility.Visible;
                    SetFocus(row,reason:"existing-tab");
                    RenderTabs();
                }
                else if (CurrentLayoutMode != ConsoleLayoutMode.Single && _openedIds.Contains(row.Account.Id))
                {
                    // 多画面下点标签 = 把焦点移到那一格，布局不变
                    bool returningToView = !ViewPage.IsVisible;
                    _showGeneralSettings = false;
                    ConfigPage.Visibility = Visibility.Collapsed;
                    ViewPage.Visibility = Visibility.Visible;
                    ViewOps.Visibility = Visibility.Visible;
                    SetFocus(row, reason: "tab-click");
                    if (returningToView) SyncNativeVisibility();
                    FocusUnprotectedRdpSelection(row);
                }
                else { _showGeneralSettings = false; _ = OpenManualViewAsync(row); }
            };

            if (row != null) row.ChipText = label;
            return chip;
        }

        // ── 页面切换 ─────────────────────────────────────────────────────────

        private void ShowConfigPage()
        {
            CaptureRemoteMaskSettingsTarget();
            foreach (var row in _rows)
                row.Console?.SetForegroundActive(false);
            _viewing = null;
            SetShieldReleased(false);
            ConfigPage.Visibility = Visibility.Visible;
            SetBusyVisible(false);
            ViewPage.Visibility = Visibility.Collapsed;
            ViewOps.Visibility = Visibility.Collapsed;
            RefreshViewportAspect();
            SyncNativeVisibility();
            RenderTabs();
            RebuildUserList();
        }

        private void ArmShieldForNewTab(UserRow row)
        {
            // 只有 _openedIds 首次加入才调用：这是“新标签创建”，不是重复重绘。
            SetShieldReleased(false);
            _shieldPendingAfterBusy = false;
            _shieldPendingNewTab = row;
            _shieldWatchedConsole = null;
            _shieldWatchedGeneration = -1;
            _shieldWatchedHandle = IntPtr.Zero;
            ShieldTrace("new-tab", row);
        }

        private async Task<(bool ok, string reason)> ShowViewPageAsync(UserRow row, Func<bool>? authorize = null,
            RdpSessionOperation.Session? expectedSession = null, bool reconnectLocal = false)
        {
            if (RdpSessionOperation.IsDesktopExiting) return (false, "应用正在退出。");
            if (AccountScope.IsPrimaryUser(row.Account)) return (false, "主会话无需连接 RDP。");
            if(!RdpBackendPolicy.UsesLegacy(row.Account))return (false,RdpBackendPolicy.ManualRequired);
            InputTrace.Write("SHOW_VIEW", "打开画面：" + row.Account.Caption + " 会话=" + row.Console?.CurrentSessionId
                + " 已有Console=" + (row.Console != null));
            foreach (var item in _rows)
                item.Console?.SetForegroundActive(ReferenceEquals(item, row));
            _viewing = row;
            bool newTab = _openedIds.Add(row.Account.Id); // 首次打开才创建新标签
            SetShieldReleased(false);
            ConfigPage.Visibility = Visibility.Collapsed;
            ViewPage.Visibility = Visibility.Visible;
            ViewOps.Visibility = Visibility.Visible;
            SetBusyVisible(!row.Console?.IsConnected ?? true);
            RenderTabs();
            if (newTab) ArmShieldForNewTab(row);

            if (row.Console == null) InitializeConsole(row);
            row.Console.BindAccount(row.Account);

            // 焦点格子立刻固定下来：即使还没连上，布局也知道该把谁放第一位。
            _focusTile = EnsureTile(row);
            UpdateTileChrome();
            ApplyLayout();

            // ★ 这里原来在下面 alreadyConnected 分支里又调了一次 ApplyLayout()，
            //   两次测量可能读到不同的视口宽度（滚动条/布局尚未收敛），
            //   导致画面宽度在两个值之间跳一下 —— 用户看到的就是"切标签时左右晃"。
            //   已改为：需要时就地重排一次，且测量前保证布局已收敛。

            // ★ 关键：RDP 控件是 WindowsFormsHost（独立 HWND），
            //   一旦可见就会立刻显示它的"启动画面"（黑底 + 转圈动画），
            //   而且这个原生子窗口会**盖住所有 WPF 元素**（含左侧导航、顶栏）。
            //   所以：未连接时先不显示 Tile，等连接成功后再显示，
            //   期间显示我们自己的加载提示（纯 WPF，不会盖住任何东西）。
            //
            // ★ 控件本身已经在 Tile 里且**从不移除**，这里只切 Tile 可见性。
            bool alreadyConnected = !reconnectLocal && row.Console.IsConnected;
            if (alreadyConnected)
            {
                // 已连接：格子只可能在上面 ApplyLayout 时才第一次可见，
                // 这里把布局更新推到布局阶段之后，避免同一拍内重复测量。
                row.Console.OnShown();

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ReferenceEquals(row, _viewing)) return;
                    ApplyLayout();
                    FocusUnprotectedRdpSelection(row);
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }

            row.Console.SetForegroundActive(true);
            if (!newTab) _shieldPendingAfterBusy = !alreadyConnected;
            UpdateShield();
            row.Console.EnsureInputRestored();

            if (!alreadyConnected)
            {
                if (!reconnectLocal && authorize == null && row.Console.IsRdpConnecting)
                {
                    SetNativeBusyMessage("正在连接 " + row.Account.Caption + " …");
                    return (true, "画面正在连接。");
                }
                var result = await ConnectAsync(row, authorize, expectedSession, reconnectLocal);
                // 连接完成（无论成功失败）才挂上控件；
                // 失败时控件保持不显示，用户能看到我们的错误提示而不是黑屏。
                if (result.ok && ReferenceEquals(row, _viewing))
                {
                    EnsureTile(row);
                    ApplyLayout();
                    row.Console.OnShown();
                    if (ReferenceEquals(_shieldPendingNewTab, row))
                    {
                        // 新标签只登记待保护，必须等真正的 RDP 画面挂载后再消费。
                        _shieldPendingNewTab = null;
                        SetShieldReleased(false);
                        ShieldTrace("native-mounted", row);
                        UpdateShield();
                    }
                    SetBusyVisible(false);
                    RefreshShieldAfterLayout(row);
                    FocusUnprotectedRdpSelection(row);
                }
                return result;
            }
            return (true, "画面已连接。");
        }

        private void FocusUnprotectedRdpSelection(UserRow row)
        {
            if (App.Config.Settings.RdpCaptureOnClick || row.Console is not { } console) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!App.Config.Settings.RdpCaptureOnClick && !_busyVisible && !_pageHidden && ViewPage.IsVisible
                    && ReferenceEquals(row, _viewing) && ReferenceEquals(console, row.Console)
                    && console.IsConnected && !console.RdpSurfaceHasFocus)
                    console.ForceKeyboardFocus();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>
        /// 连接指定账号。返回 (是否成功, 失败原因)。
        /// ★ 返回原因是为了让自动连接能记录"为什么失败"，
        ///   否则日志只剩一个空的 "自动连接失败：A2 → "（用户反馈看不出原因）。
        /// </summary>
        private async Task<(bool ok, string reason)> ConnectAsync(UserRow row, Func<bool>? authorize = null,
            RdpSessionOperation.Session? expectedSession = null, bool reconnectLocal = false)
        {
            if (AccountScope.IsPrimaryUser(row.Account)) return (false, "主会话无需连接 RDP。");
            if(!RdpBackendPolicy.UsesLegacy(row.Account))return (false,RdpBackendPolicy.ManualRequired);
            if (row.Console == null) return (false, "Console 未初始化");
            if (ReferenceEquals(row, _viewing))
                SetBusyVisible(true, (reconnectLocal ? "正在重连 " : "正在连接 ") + row.Account.Caption + " …");
            if (!row.Console.IsConnected) RdpViewStatus.Set(row.Account.Id, new("connecting"));

            try
            {
                int sessionId = 0;
                if (!reconnectLocal && RdpConsole.UsesLocalSession(row.Account))
                {
                    if (authorize != null)
                        sessionId = expectedSession?.Id ?? 0;
                    else if (row.Account.RdpBackend == RdpClientBackend.FreeRdp)
                        sessionId = AccountStateCenter.Get(row.Account.Id)?.SessionId ?? 0;
                    else
                        sessionId = await WaitForLocalRdpSessionAsync(row);
                }
                var (ok, msg) = reconnectLocal
                    ? await row.Console.ReconnectLocalAsync(row.Account, App.Config.Settings, authorize)
                    : await row.Console.ConnectAsync(row.Account, App.Config.Settings, sessionId, authorize, expectedSession);
                // ★ T12：连接成功后请求一次延迟工作集回收（10s 静置后由 TickHub 执行，
                //   仅整理本机宿主，重复调用只前移计时）。
                if (ok && RdpConsole.UsesLocalSession(row.Account)) Services.WorkingSetTrim.RequestTrim("会话连接成功");
                // 先在动画仍关闭不了 RDP 输入时锁定，再由 SetBusyVisible(false)
                // 在动画结束边界立即把保护层交接到真实视口。
                if (ok && ReferenceEquals(row, _viewing))
                {
                    _shieldPendingAfterBusy = true;
                    SetShieldReleased(false);
                }
                if (ReferenceEquals(row, _viewing))
                {
                    SetBusyVisible(!ok, msg);
                    UpdateShield();
                }
                RenderTabs();
                return (ok, string.IsNullOrWhiteSpace(msg) ? (ok ? "画面已连接。" : "连接未建立。") : msg);
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(row, _viewing)) ShowBusyError("连接出错：" + ex.Message);
                App.AppendErrorLog("ConsolePage.Connect", ex);
                return (false, "异常：" + ex.Message);
            }
            finally { PublishRdpViewStatus(row); }
        }

        private async Task<int> WaitForLocalRdpSessionAsync(UserRow row)
        {
            if (!RdpConsole.UsesLocalSession(row.Account)) return 0;
            var sessions = await SessionService.QueryAsync();
            if (!RdpConsole.UsesLocalSession(row.Account)) return 0;
            Debug("查询会话：共 " + sessions.Count + " 条 · "
                  + string.Join(" | ", sessions.Select(x => x.UserName + "#" + x.Id + "=" + x.State)));
            var session = SessionService.Find(sessions, row.Account.UserName);
            if (session != null) return session.Id;

            // 本地登录后会话可能尚未登记。等候一小段时间，再让 RDP 使用保存的凭据登录。
            if (ReferenceEquals(row, _viewing))
                SetNativeBusyMessage("等待用户「" + row.Account.Caption + "」的会话就绪…");
            Debug("会话暂未出现，开始轮询等待（最多 15 秒）");
            for (int i = 0; i < 15; i++)
            {
                await Task.Delay(1000);
                if (!RdpConsole.UsesLocalSession(row.Account)) return 0;
                try
                {
                    var again = await SessionService.QueryAsync();
                    if (!RdpConsole.UsesLocalSession(row.Account)) return 0;
                    session = SessionService.Find(again, row.Account.UserName);
                    if (session == null) continue;
                    Debug("会话已出现：ID=" + session.Id + "（等待 " + (i + 1) + " 秒）");
                    return session.Id;
                }
                catch { }
            }
            if (ReferenceEquals(row, _viewing))
                SetNativeBusyMessage("用户「" + row.Account.Caption + "」当前未登录，正在尝试用保存的凭据登录…");
            Debug("等待 15 秒后仍无会话，走 RDP 自动登录流程");
            return 0;
        }

        private bool UseInlineConnectionStatus => _viewing is { } row &&
            (row.Account.RdpBackend == RdpClientBackend.FreeRdp || row.Console is { UsesFreeRdp: true } or { ClosingFreeRdp: true });

        private void SetNativeBusyMessage(string message)
        {
            _busyMessage = message;
            if (_busyText != null) _busyText.Text = message;
        }

        private void SetBusyVisible(bool visible, string? message = null)
        {
            _busyVisible = visible;
            if (!visible) _busyMessage = "正在连接…";
            else if (message != null) _busyMessage = message;
            bool inline = UseInlineConnectionStatus;
            bool showInline = visible && inline;
            var inlineVisibility = showInline ? Visibility.Visible : Visibility.Collapsed;
            if (FreeRdpConnectionStatus.Visibility != inlineVisibility)
            {
                FreeRdpConnectionStatus.Visibility = inlineVisibility;
                RefreshFreeRdpViewOps();
            }
            if (showInline && FreeRdpConnectionStatus.Text != _busyMessage)
            {
                FreeRdpConnectionStatus.Text = _busyMessage;
                System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(FreeRdpConnectionStatus)
                    ?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
            }
            else if (!showInline)
            {
                FreeRdpConnectionStatus.Text = string.Empty;
            }
            if (inline)
            {
                if (_busyOverlayWindow?.IsRequested == true) _busyOverlayWindow.RequestHideOverlay();
            }
            else if (visible && ViewPage.Visibility == Visibility.Visible
                && Window.GetWindow(this) is { IsVisible: true, WindowState: not WindowState.Minimized })
            {
                EnsureBusyOverlayWindow();
                SetNativeBusyMessage(_busyMessage);
                SyncBusyOverlaySize();
                _busyOverlayWindow?.ShowOverlay(OverlayAnchorWidth(), OverlayAnchorHeight());
                MainWindowRef?.BringNavigationToFront();
            }
            else if (_busyOverlayWindow?.IsRequested == true)
            {
                _busyOverlayWindow.HideOverlay();
            }
            if (!visible)
            {
                if (_busyReconnectButton != null) _busyReconnectButton.Visibility = Visibility.Collapsed;
                // 启动动画结束就是保护层接管输入的时刻。先同步请求显示，
                // 再等 Loaded 布局校准，不能等下一次切页或偶发的生命周期事件。
                if (_shieldPendingAfterBusy && _viewing != null)
                {
                    var row = _viewing;
                    _shieldPendingAfterBusy = false;
                    SetShieldReleased(false);
                    RefreshShieldAfterLayout(row);
                    Debug("启动动画结束 → 立即挂保护层");
                }
                else if (_viewing != null) UpdateShield();
            }
        }

        /// <summary>
        /// 控制台页日志。与 RdpConsole.Debug 同样的分级策略：
        /// 正常状态不落盘，只记录异常/关键跃迁（详见那边的说明）。
        /// </summary>
        private static void Debug(string msg)
        {
            if (msg == null) return;
            try
            {
                if (!RdpConsole.VerboseLog && !IsImportant(msg)) return;
                ApplicationLog.Write("rdp-debug", "[Console] " + msg);
            }
            catch { }
        }

        private static bool IsImportant(string m)
        {
            if (m.Contains("失败") || m.Contains("异常") || m.Contains("拒绝")
                || m.Contains("超时") || m.Contains("错误") || m.Contains("不可用")
                || m.Contains("跳过") || m.Contains("警告") || m.Contains("不匹配")
                || m.Contains("无响应") || m.Contains("未就绪"))
                return true;
            if (m.Contains("注入代理已投送") || m.Contains("注入代理已连接")
                || m.Contains("进入自由视角") || m.Contains("退出自由视角")
                || m.Contains("真实会话号") || m.Contains("通道投送成功")
                || m.Contains("已连上") || m.Contains("连接成功")
                || m.Contains("自动连接"))
                return true;
            return false;
        }

        /// <summary>
        /// 连接失败时把遮罩变成「错误态」：允许退出、给一个重连按钮。
        /// 否则用户会卡在全黑画面上不知道发生了什么。
        /// </summary>
        private void ShowBusyError(string message)
        {
            SetBusyVisible(true, message);
            if (!UseInlineConnectionStatus && _busyReconnectButton != null)
                _busyReconnectButton.Visibility = Visibility.Visible;
        }

        private async void BtnBusyReconnect_Click(object sender, RoutedEventArgs e) => await ReconnectViewedAsync();

        // ── 用户列表 ─────────────────────────────────────────────────────────

        private void RefreshRdpAccountProjection()
        {
            var accounts = AccountScope.Accounts(App.Config).Where(a => !AccountScope.IsPrimaryUser(a, App.Config))
                .Select((a, index) => new { a, index })
                .OrderBy(x => x.a.SortOrder <= 0 ? x.index + 1 : x.a.SortOrder).Select(x => x.a).ToList();

            // 保留已有 Console，按账号 Id 对齐
            var old = _rows.GroupBy(r=>r.Account.Id,StringComparer.Ordinal).Where(g=>g.Count()==1)
                .ToDictionary(g=>g.Key,g=>g.Single(),StringComparer.Ordinal);
            _rows.Clear();
            foreach (var a in accounts)
            {
                if (old.TryGetValue(a.Id, out var r)) { r.Account = a; _rows.Add(r); }
                else _rows.Add(new UserRow { Account = a });
            }

            if (_editing != null && !_rows.Contains(_editing)) _editing = null;
            if (_viewing != null && !_rows.Contains(_viewing)) _viewing = null;
            _checkedIds.IntersectWith(_rows.Select(row => row.Account.Id));
            CloseInvalidNativeTabs();
        }

        internal void RebuildUserList()
        {
            RefreshRdpAccountProjection();
            var panel = new StackPanel();

            if (!_generalSettingsInSidebar) panel.Children.Add(BuildSettingsRow());

            foreach (var row in _rows) panel.Children.Add(BuildRow(row));
            UserList.ItemsSource = new[] { panel };

            NoUserHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            UpdateOpenSelectedButton();

            if (_showGeneralSettings) SetLocalGeneralSettingsVisible(true);
            else if (_editing != null) LoadConfigFields(_editing);
            else if (_generalSettingsInSidebar && ConfigPanel.IsVisible && MainWindowRef != null)
                MainWindowRef.NavigateTo("rdp-settings");
            else ShowNoSelection();
        }

        private UIElement BuildRow(UserRow row)
        {
            bool on = ReferenceEquals(row, _editing);
            bool isChecked = _checkedIds.Contains(row.Account.Id);

            var border = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = Cursors.Hand,
                Background = on
                    ? UiBrush.Get("DesktopAccent", 0x2E)
                    : UiBrush.Get("TextPrimary", 0x0E),
                BorderBrush = on
                    ? UiBrush.Get("DesktopAccent", 0x77)
                    : UiBrush.Get("TextPrimary", 0x18),
                BorderThickness = new Thickness(1),
                AllowDrop = true
            };

            // ★ 三列布局，各司其职：
            //   [勾选框 26px] [用户名+地址 *] [状态灯 Auto]
            //   状态灯之前和勾选框挤在同一格，看起来像"勾选框里有个点"。
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });

            // ── 第 1 列：勾选框（大一点，好点）──
            var check = new CheckBox
            {
                Width = 28,
                Height = 32,
                IsChecked = isChecked,
                Style = (Style)FindResource("GlassCheckBox"),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = isChecked ? "取消选择 " + row.Account.Caption : "选择 " + row.Account.Caption,
            };
            check.Checked += (_, _) => SetRdpOpenSelected(row.Account.Id, true);
            check.Unchecked += (_, _) => SetRdpOpenSelected(row.Account.Id, false);
            row.OpenCheckBox = check;
            System.Windows.Automation.AutomationProperties.SetName(check, "选择 " + row.Account.Caption);
            Grid.SetColumn(check, 0);
            grid.Children.Add(check);

            // ── 第 2 列：用户名 + 地址（只显示一次）──
            var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textCol.Children.Add(new TextBlock
            {
                Text = row.Account.Caption,
                FontSize = 11.5,
                FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = UiBrush.Get(on ? "TextPrimary" : "TextSecondary")
            });

            string hostText = string.IsNullOrWhiteSpace(row.Account.RdpHost)
                ? "自动地址"
                : row.Account.RdpHost + ":" + (row.Account.RdpPort > 0 ? row.Account.RdpPort : 3389);
            textCol.Children.Add(new TextBlock
            {
                Text = hostText,
                FontSize = 9,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = UiBrush.Get("TextMuted")
            });
            Grid.SetColumn(textCol, 1);
            grid.Children.Add(textCol);

            // ── 第 3 列：连接状态灯（独立位置，不再占用勾选框）──
            var dot = new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 2, 0),
                Background = row.Console?.IsConnected == true
                    ? UiBrush.Get("MintBrush")
                    : UiBrush.Get("TextSecondary", 0x55),
                ToolTip = row.Console?.IsConnected == true ? "画面已连接" : "未连接"
            };
            Grid.SetColumn(dot, 2);
            grid.Children.Add(dot);

            var dragHandle = new Border
            {
                Width = 24,
                Height = 32,
                Background = Brushes.Transparent,
                Cursor = Cursors.SizeAll,
                ToolTip = "拖动调整顺序",
                AllowDrop = true
            };
            System.Windows.Automation.AutomationProperties.SetName(dragHandle, "拖动排序 " + row.Account.Caption);
            dragHandle.Child = new TextBlock
            {
                Text = "⋮⋮",
                FontSize = 13,
                Foreground = UiBrush.Get("TextMuted"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(dragHandle, 3);
            grid.Children.Add(dragHandle);
            if (_generalSettingsInSidebar)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var open = new Button { Content = "打开画面", Style = (Style)FindResource("DesktopButton"), Margin = new Thickness(10,0,0,0) };
                open.Click += (_, _) => _ = OpenManualViewAsync(row);
                Grid.SetColumn(open, 4);
                grid.Children.Add(open);
            }
            dragHandle.PreviewMouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                try { DragDrop.DoDragDrop(dragHandle, new DataObject("SoulLinkAccount", row.Account.Id), DragDropEffects.Move); } catch { }
            };

            border.Child = grid;

            // 卡片空白区可拖动排序；单击、勾选和右键仍保持各自行为。
            Point dragStart = default;
            bool canDragRow = false;
            border.PreviewMouseLeftButtonDown += (_, ev) =>
            {
                canDragRow = !check.IsMouseOver;
                dragStart = ev.GetPosition(border);
            };
            border.MouseMove += (_, ev) =>
            {
                if (!canDragRow || ev.LeftButton != MouseButtonState.Pressed ||
                    Mouse.Captured is System.Windows.Controls.Primitives.ButtonBase || ev.Handled) return;
                var delta = ev.GetPosition(border) - dragStart;
                if (Math.Abs(delta.X) < 7 && Math.Abs(delta.Y) < 7) return;
                try { DragDrop.DoDragDrop(border, row.Account.Id, DragDropEffects.Move); } catch { }
            };
            border.DragOver += (_, ev) =>
            {
                if (ev.Data.GetDataPresent("SoulLinkAccount"))
                {
                    ev.Effects = DragDropEffects.Move;
                    border.BorderBrush = UiBrush.Get("CyanBrush");
                }
                ev.Handled = true;
            };
            border.DragLeave += (_, __) => border.BorderBrush = on ? UiBrush.Get("DesktopAccent", 0x77) : UiBrush.Get("TextPrimary", 0x18);
            border.Drop += (_, ev) =>
            {
                if (!ev.Data.GetDataPresent("SoulLinkAccount")) return;
                string sourceId = (string)ev.Data.GetData("SoulLinkAccount");
                int from = App.Config.Accounts.FindIndex(a => a.Id == sourceId);
                int to = App.Config.Accounts.FindIndex(a => a.Id == row.Account.Id);
                if (from < 0 || to < 0 || from == to) return;
                var moved = App.Config.Accounts[from];
                App.Config.Accounts.RemoveAt(from);
                App.Config.Accounts.Insert(to, moved);
                for (int i = 0; i < App.Config.Accounts.Count; i++) App.Config.Accounts[i].SortOrder = i + 1;
                ConfigStore.Save(App.Config);
                RebuildUserList();
                LogBus.Ok("用户顺序已保存", moved.Caption + " → 第 " + (to + 1) + " 位");
                ev.Handled = true;
            };

            // ── 行点击 ──
            border.MouseLeftButtonUp += (_, ev) =>
            {
                if (check.IsMouseOver) return;
                // Ctrl / Shift = 切换勾选
                if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
                {
                    ToggleCheck(row.Account.Id);
                    return;
                }

                _showGeneralSettings = false;
                SetLocalGeneralSettingsVisible(false);
                if (_generalSettingsInSidebar && MainWindowRef != null)
                {
                    _ = OpenManualViewAsync(row);
                    return;
                }
                _editing = row;
                LoadConfigFields(row);
                RebuildUserList();
            };

            border.MouseLeftButtonDown += (_, ev) =>
            {
                if (!check.IsMouseOver && !_generalSettingsInSidebar && ev.ClickCount == 2)
                {
                    ev.Handled = true;
                    _ = OpenManualViewAsync(row);
                }
            };

            // ── 右键菜单（用户要求：复制 / 删除）──
            border.ContextMenu = BuildUserContextMenu(row);

            return border;
        }

        /// <summary>
        /// 用户列表第一条：通用设置。样式跟用户卡片一样，点了右侧显示设置内容。
        /// </summary>
        private bool _showGeneralSettings;
        private bool _generalSettingsInSidebar;

        internal RdpGeneralSettings DetachGeneralSettingsForSidebar()
        {
            if (GeneralSettingsPanel.Parent is Panel panel) panel.Children.Remove(GeneralSettingsPanel);
            _generalSettingsInSidebar = true;
            // The desktop title bar owns navigation, batch selection and layout in this host.
            ConfigChipHost.Visibility = BtnLayout.Visibility = IdleLayout.Visibility = Visibility.Collapsed;
            GeneralSettingsPanel.Visibility = Visibility.Visible;
            return GeneralSettingsPanel;
        }

        internal void RefreshStandaloneGeneralSettings()
        {
            CaptureRemoteMaskSettingsTarget();
            if (_rows.Count == 0) RefreshRdpAccountProjection();
            GeneralSettingsPanel.Reload();
            RefreshRemoteViewportMask();
        }

        private UserRow? _idleTarget;
        private bool _choosingConnections;

        private void SyncIdleCanvas()
        {
            if (!_generalSettingsInSidebar) return;
            if (_viewing != null)
            {
                _idleTarget = _viewing;
                _choosingConnections = false;
            }
            if (_idleTarget == null || !_rows.Contains(_idleTarget))
                _idleTarget = _rows.FirstOrDefault(r => _openedIds.Contains(r.Account.Id)) ?? _editing ?? _rows.FirstOrDefault();
            bool idle = ConfigPage.Visibility == Visibility.Visible && !_choosingConnections && _idleTarget != null;
            ConnectionList.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
            BackToCanvas.Visibility = _choosingConnections && _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            IdleScreen.Visibility = IdleTools.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
            if (!idle || _idleTarget is not { } row) return;
            bool opened = _openedIds.Contains(row.Account.Id);
            IdleCaption.Text = (string.IsNullOrWhiteSpace(row.Account.UserName) ? row.Account.Caption : row.Account.UserName) + "   ·   RDP";
            IdleTitle.Text = opened ? "画面已打开" : _openedIds.Count == 0 ? "还没有打开的画面" : "当前账号尚未打开画面";
            IdleHint.Text = opened ? "可返回已打开的会话" : "在上方选择账号，再打开桌面。断开画面后 Windows 仍保持登录。";
            IdleOpenLabel.Text = opened ? "返回画面" : $"打开 {row.Account.Caption} 画面";
            IdleDisconnect.IsEnabled = opened;
            IdleAspect.IsChecked = ViewportAspectRequested;
        }

        private void IdleOpen_Click(object sender, RoutedEventArgs e)
        {
            if (_idleTarget is not { } row || !_rows.Contains(row) || !AccountScope.IsAllowed(row.Account)) return;
            if (_openedIds.Contains(row.Account.Id) && row.Chip != null)
                row.Chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, row.Chip));
            else _ = OpenManualViewAsync(row);
        }

        private void IdleAspect_Click(object sender, RoutedEventArgs e)
            => BtnLockViewportAspect.IsChecked = IdleAspect.IsChecked;

        private void IdleDisconnect_Click(object sender, RoutedEventArgs e)
        {
            if (_idleTarget is { } row && _openedIds.Contains(row.Account.Id)) CloseViewPage(row);
        }

        private void BackToCanvas_Click(object sender, RoutedEventArgs e)
        {
            _choosingConnections = false;
            RenderTabs();
        }

        private void ShowConnections_Click(object sender, RoutedEventArgs e) => ChooseConnections();

        internal void ChooseConnections()
        {
            _choosingConnections = true;
            ShowConfigPage();
        }

        private void OpenRdpEditor_Click(object sender, RoutedEventArgs e)
        {
            if (_generalSettingsInSidebar && MainWindowRef is { } host && CurrentRdpAccountId is { } id)
                host.OpenRdpUserSettings(id);
            else ShowConfigPage();
        }

        private void SetLocalGeneralSettingsVisible(bool visible)
        {
            if (!_generalSettingsInSidebar)
                GeneralSettingsPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private UIElement BuildSettingsRow()
        {
            bool on = _showGeneralSettings;

            var border = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
                Background = on
                    ? UiBrush.Get("DesktopAccent", 0x2E)
                    : UiBrush.Get("TextPrimary", 0x0E),
                BorderBrush = on
                    ? UiBrush.Get("DesktopAccent", 0x77)
                    : UiBrush.Get("TextPrimary", 0x18),
                BorderThickness = new Thickness(1)
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = "\uE713",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0),
                Foreground = UiBrush.Get(on ? "TextPrimary" : "TextSecondary")
            });
            sp.Children.Add(new TextBlock
            {
                Text = "通用设置",
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = UiBrush.Get(on ? "TextPrimary" : "TextSecondary")
            });

            border.Child = sp;
            border.MouseLeftButtonUp += (_, __) =>
            {
                ShowGeneralSettings();
            };
            return border;
        }

        /// <summary>
        /// 在右侧显示「通用设置」。
        /// 复用配置区的表单，但隐藏所有"用户级"字段，只留灵敏度与热键。
        /// </summary>
        public void ShowGeneralSettings()
        {
            if (_generalSettingsInSidebar && Window.GetWindow(this) is MainWindow host)
            {
                host.NavigateTo("rdp-settings");
                return;
            }
            CaptureRemoteMaskSettingsTarget();
            _showGeneralSettings = true;
            _editing = null;
            _viewing = null;
            SetShieldReleased(false);
            ConfigPage.Visibility = Visibility.Visible;
            ViewPage.Visibility = Visibility.Collapsed;
            ViewOps.Visibility = Visibility.Collapsed;
            NoSelectionHint.Visibility = Visibility.Collapsed;
            ConfigPanel.Visibility = Visibility.Collapsed;
            SetLocalGeneralSettingsVisible(true);
            // ★ 重新读一遍配置：网页可能改过录制参数（帧率/画质/保留），
            //   本控件只在 Loaded 时读一次，不重读就会显示旧值，
            //   而且用户随手一改就会把旧值回写覆盖掉网页的设置。
            try { GeneralSettingsPanel.Reload(); } catch { }
            SetBusyVisible(false);
            SyncNativeVisibility();
            RebuildUserList();
            RenderTabs();
            RefreshRemoteViewportMask();
        }

        internal bool IsRdpOpenSelected(string accountId) => _checkedIds.Contains(accountId);

        private void ToggleCheck(string accountId) => SetRdpOpenSelected(accountId, !IsRdpOpenSelected(accountId));

        internal bool SetRdpOpenSelected(string accountId, bool selected)
        {
            var row = _rows.FirstOrDefault(candidate => candidate.Account.Id == accountId);
            selected = selected && row != null && App.Config.Accounts.Contains(row.Account) &&
                AccountScope.IsAllowed(row.Account) && !AccountScope.IsPrimaryUser(row.Account);
            if (selected) _checkedIds.Add(accountId);
            else _checkedIds.Remove(accountId);
            if (row?.OpenCheckBox is { } check)
            {
                check.IsChecked = selected;
                check.ToolTip = (selected ? "取消选择 " : "选择 ") + row.Account.Caption;
            }
            UpdateOpenSelectedButton();
            return selected;
        }

        private void UpdateOpenSelectedButton()
        {
            BtnOpenSelected.Visibility = _checkedIds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            BtnOpenSelected.IsEnabled = !_openingSelectedRdpViews;
            OpenSelectedText.Text = $"打开所选 {_checkedIds.Count} 个画面";
        }

        /// <summary>用户行的右键菜单。</summary>
        private ContextMenu BuildUserContextMenu(UserRow row)
        {
            var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };

            var miOpen = new MenuItem { Header = "打开画面" };
            miOpen.Click += (_, __) => _ = OpenManualViewAsync(row);
            menu.Items.Add(miOpen);

            var miConfig = new MenuItem { Header = "编辑配置" };
            miConfig.Click += (_, __) => { if (_generalSettingsInSidebar && MainWindowRef != null) { MainWindowRef.OpenRdpUserSettings(row.Account.Id); return; } _showGeneralSettings = false; SetLocalGeneralSettingsVisible(false); _editing = row; RebuildUserList(); };
            menu.Items.Add(miConfig);

            menu.Items.Add(new Separator());

            if (!AccountScope.IsLanAgentPaired(row.Account))
            {
                var miCopy = new MenuItem { Header = "复制一份" };
                miCopy.Click += (_, __) => DuplicateUser(row);
                menu.Items.Add(miCopy);
            }

            var miCheck = new MenuItem();
            menu.Opened += (_, _) => miCheck.Header = IsRdpOpenSelected(row.Account.Id) ? "取消勾选" : "勾选";
            miCheck.Click += (_, __) => ToggleCheck(row.Account.Id);
            menu.Items.Add(miCheck);

            menu.Items.Add(new Separator());

            // ★ Windows 账户在「账号与会话」页管理，此处处理连接配置。
            //   两处都叫「删除用户」是「删了又回来」的错觉来源。
            var miDel = new MenuItem { Header = "移除此配置" };
            miDel.Click += (_, __) => RemoveUser(row);
            menu.Items.Add(miDel);

            return menu;
        }

        /// <summary>复制一个用户配置（便于批量建号）。</summary>
        private void DuplicateUser(UserRow row)
        {
            var src = row.Account;
            if (AccountScope.IsLanAgentPaired(src)) return;
            var copy = new Account
            {
                UserName = src.UserName,
                DisplayName = src.Caption + " (副本)",
                PasswordCipher = src.PasswordCipher,
                SessionId = src.SessionId,
                Note = src.Note,
                RdpHost = src.RdpHost,
                RdpPort = src.RdpPort,
                RdpCertificateFingerprint = src.RdpCertificateFingerprint,
                RdpBackend = src.RdpBackend,
                RdpNativeGraphicsAdapter = src.RdpNativeGraphicsAdapter,
                RdpNativeGraphicsCodec = src.RdpNativeGraphicsCodec,
                RdpInitialRenderMode = src.RdpInitialRenderMode,
                RdpAutomaticMaskEnabled = src.RdpAutomaticMaskEnabled,
                RdpTransportPauseMask = src.RdpTransportPauseMask,
                RdpFrontendPauseMask = src.RdpFrontendPauseMask,
                RdpH264HardwareDecode = src.RdpH264HardwareDecode,
                RdpH264DecodePreference = src.RdpH264DecodePreference,
                RdpUseNativeDxgi = src.RdpUseNativeDxgi,
                RdpGraphicsCodecMode = src.RdpGraphicsCodecMode,
                RdpReducedFrameRate = src.RdpReducedFrameRate,
                RdpBgiIdleSeconds = src.RdpBgiIdleSeconds,
                RdpInputIdleSeconds = src.RdpInputIdleSeconds,
                RdpUserName = src.RdpUserName,
                IconBase64 = src.IconBase64,
                RdpWidth = src.RdpWidth,
                RdpHeight = src.RdpHeight,
                RdpScaleMode = src.RdpScaleMode,
                RdpNativeScaleMode = src.RdpNativeScaleMode,
                RdpColorDepth = src.RdpColorDepth,
                RdpAutoDisconnect = src.RdpAutoDisconnect,
                SafeDesktopEnabled = src.SafeDesktopEnabled,
                RdpLowBandwidth = src.RdpLowBandwidth,
                RdpAudioMode = src.RdpAudioMode,
                RdpAudioCapture = src.RdpAudioCapture,
                RdpNetworkConnectionType = src.RdpNetworkConnectionType,
                RdpPerformanceMode = src.RdpPerformanceMode,
                RdpKeyboardHookMode = src.RdpKeyboardHookMode,
                RdpRedirectPrinters = src.RdpRedirectPrinters,
                RdpRedirectClipboard = src.RdpRedirectClipboard,
                RdpRedirectSmartCards = src.RdpRedirectSmartCards,
                RdpRedirectPorts = src.RdpRedirectPorts,
                RdpRedirectDrives = src.RdpRedirectDrives
            };

            App.Config.Accounts.Add(copy);
            ConfigStore.Save(App.Config);

            var newRow = new UserRow { Account = copy };
            _rows.Add(newRow);
            _editing = newRow;
            RebuildUserList();
            LogBus.Ok("已复制用户配置：" + copy.DisplayName);
        }

        private void ShowNoSelection()
        {
            NoSelectionHint.Visibility = Visibility.Visible;
            ConfigPanel.Visibility = Visibility.Collapsed;
            SetLocalGeneralSettingsVisible(false);
        }

        /// <summary>
        /// 用户配置页里"改了就立刻存"的控件。
        ///
        /// ★ 为什么需要：这些下拉框/复选框原来**没有绑定任何事件**，
        ///   改完不点「保存配置」就等于没改，用户反馈"设置好了下次打开又没了"。
        ///   这里统一挂上自动保存，跟通用设置页的行为保持一致。
        /// </summary>
        private void HookAutoSave()
        {
            if (_autoSaveHooked) return;
            _autoSaveHooked = true;

            foreach (var box in new[] { DepthCombo, ScaleCombo, PerformanceCombo, NetworkCombo, AudioCombo, KeyboardCombo })
                box.SelectionChanged += (_, __) => AutoSaveConfig();

            foreach (var check in new[] { AutoDiscCheck, AudioCaptureCheck, ClipboardCheck, PrintersCheck,
                                          SmartCardsCheck, PortsCheck, DrivesCheck })
            {
                check.Checked += (_, __) => AutoSaveConfig();
                check.Unchecked += (_, __) => AutoSaveConfig();
            }
        }

        private bool _autoSaveHooked;
        private bool _suppressAutoSave;
        private bool _loadingConfig;
        private string? _configScrollAccountId;

        /// <summary>
        /// 把当前表单里的"非文本"选项写回账号并保存。
        /// 文本类字段（名字/地址/端口/分辨率）仍需点「保存配置」——避免边输边存把密码框清空。
        /// </summary>
        private void AutoSaveConfig()
        {
            if (_suppressAutoSave || _loadingConfig) return;
            var row = _editing;
            if (row == null) return;

            var a = row.Account;
            if(a.RdpBackend!=RdpClientBackend.SoulLink)
                a.RdpColorDepth = TagOf(DepthCombo, a.RdpColorDepth > 0 ? a.RdpColorDepth : 32);
            SaveScaleChoice(a);
            a.RdpPerformanceMode = TagOf(PerformanceCombo, a.RdpPerformanceMode);
            a.RdpNetworkConnectionType = TagOf(NetworkCombo, a.RdpNetworkConnectionType);
            a.RdpAudioMode = TagOf(AudioCombo, a.RdpAudioMode);
            int keyboardMode = TagOf(KeyboardCombo, a.RdpKeyboardHookMode);
            bool keyboardChanged = a.RdpKeyboardHookMode != keyboardMode;
            a.RdpKeyboardHookMode = keyboardMode;

            if (AutoDiscCheck.IsEnabled && RdpConsole.UsesLocalSession(a)) a.RdpAutoDisconnect = AutoDiscCheck.IsChecked == true;
            a.RdpAudioCapture = AudioCaptureCheck.IsChecked == true;
            a.RdpRedirectClipboard = ClipboardCheck.IsChecked == true;
            a.RdpRedirectPrinters = PrintersCheck.IsChecked == true;
            a.RdpRedirectSmartCards = SmartCardsCheck.IsChecked == true;
            a.RdpRedirectPorts = PortsCheck.IsChecked == true;
            a.RdpRedirectDrives = DrivesCheck.IsChecked == true;

            ConfigStore.Save(App.Config);
            CfgSub.Text = ApplyToOpenConsoles(row, keyboardChanged)
                ? "已保存 · " + DateTime.Now.ToString("HH:mm:ss")
                : "已保存 · Windows 组合键将在重新连接画面后生效";
        }

        /// <summary>让已打开的画面立刻用上新参数（只对同一账号生效）。</summary>
        private bool ApplyToOpenConsoles(UserRow row, bool keyboardChanged)
        {
            var account = row.Account;
            var consoles = Application.Current.Windows.OfType<Window>().SelectMany(FindConsoles)
                .Append(row.Console).OfType<RdpConsole>().Where(console => console.Account?.Id == account.Id).Distinct();
            bool applied = true;
            foreach (var console in consoles)
            {
                if (keyboardChanged) applied &= console.ApplyKeyboardHookMode(account.RdpKeyboardHookMode);
                console.ApplyGlobalSettings();
            }
            return applied;
        }

        private static System.Collections.Generic.IEnumerable<RdpConsole> FindConsoles(DependencyObject root)
        {
            if (root is RdpConsole console) yield return console;
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var nested in FindConsoles(System.Windows.Media.VisualTreeHelper.GetChild(root, i)))
                    yield return nested;
        }

        private void LoadConfigFields(UserRow row)
        {
            NoSelectionHint.Visibility = Visibility.Collapsed;
            SetLocalGeneralSettingsVisible(false);
            _showGeneralSettings = false;
            ConfigPanel.Visibility = Visibility.Visible;

            HookAutoSave();

            // 填表期间不要触发自动保存，否则会把刚读出来的值原样写回去、
            // 还可能把 CfgSub 改成"已保存"。
            _loadingConfig = true;

            var a = row.Account;
            if (_configScrollAccountId != a.Id)
            {
                _configScrollAccountId = a.Id;
                ConfigScroll.ScrollToTop();
            }
            CfgTitle.Text = a.Caption;
            CfgSub.Text = "用户 " + a.UserName;
            LoadFreeRdpSettings(a);

            // 从通用设置切回用户配置时，恢复所有输入框
            NameBox.IsEnabled = true;
            HostBox.IsEnabled = true;
            PortBox.IsEnabled = true;
            UserBox.IsEnabled = true;

            NameBox.Text = a.DisplayName ?? "";
            HostBox.Text = a.RdpHost ?? "";
            UpdateLanPairingEntry(a);
            PortBox.Text = (a.RdpPort > 0 ? a.RdpPort : 3389).ToString();
            NativeRdpFingerprintBox.Text = a.RdpCertificateFingerprint ?? "";
            UserBox.Text = a.EffectiveRdpUserName;
            WidthBox.Text = (a.RdpWidth > 0 ? a.RdpWidth : 1280).ToString();
            HeightBox.Text = (a.RdpHeight > 0 ? a.RdpHeight : 720).ToString();

            SelectByTag(DepthCombo, (a.RdpColorDepth > 0 ? a.RdpColorDepth : 32).ToString());
            RefreshExistingScaleChoiceFor(a);
            SelectByTag(ScaleCombo, ReadScaleChoice(a).ToString());
            SelectByTag(PerformanceCombo, a.RdpPerformanceMode.ToString());
            SelectByTag(NetworkCombo, a.RdpNetworkConnectionType.ToString());
            SelectByTag(AudioCombo, a.RdpAudioMode.ToString());
            SelectByTag(KeyboardCombo, a.RdpKeyboardHookMode.ToString());
            AudioCaptureCheck.IsChecked = a.RdpAudioCapture;
            ClipboardCheck.IsChecked = a.RdpRedirectClipboard;
            PrintersCheck.IsChecked = a.RdpRedirectPrinters;
            SmartCardsCheck.IsChecked = a.RdpRedirectSmartCards;
            PortsCheck.IsChecked = a.RdpRedirectPorts;
            DrivesCheck.IsChecked = a.RdpRedirectDrives;

            AutoDiscCheck.IsEnabled = RdpConsole.UsesLocalSession(a);
            AutoDiscCheck.IsChecked = AutoDiscCheck.IsEnabled && a.RdpAutoDisconnect;
            RefreshSafeDesktopControl(a);
            PasswordBox.Password = "";

            _loadingConfig = false;
        }

        private void RefreshSafeDesktopControl(Account account)
        {
            RefreshAccountSessionSlimControl(account);
            if (!SafeDesktopService.CanConfigureAccount(account, out string reason))
            {
                SafeDesktopCheck.IsEnabled = false;
                SafeDesktopCheck.IsChecked = false;
                SafeDesktopHint.Text = reason;
                return;
            }

            bool? loadedState = SafeDesktopService.TryQueryLoadedState(account.UserName);
            bool effective = loadedState ?? account.SafeDesktopEnabled;
            if (loadedState.HasValue && account.SafeDesktopEnabled != loadedState.Value)
            {
                account.SafeDesktopEnabled = loadedState.Value;
                ConfigStore.Save(App.Config);
            }

            SafeDesktopCheck.IsEnabled = true;
            SafeDesktopCheck.IsChecked = effective;
            SafeDesktopHint.Text = effective
                ? "已配置极简桌面。取消勾选即可关闭。开启和关闭均在子账号下次登录时生效；仅断开或重连 RDP 会继续使用当前桌面。"
                : "已配置为下次登录使用原桌面。勾选可改为极简桌面。注销会关闭该会话中运行的游戏和任务。";
        }

        private async void SafeDesktopCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_loadingConfig) return;
            var row = _editing;
            if (row == null) return;
            var account = row.Account;
            bool desired = SafeDesktopCheck.IsChecked == true;
            string targetAccountId = account.Id;
            string targetUserName = account.UserName;

            SafeDesktopCheck.IsEnabled = false;
            SafeDesktopHint.Text = desired ? "正在部署纯 CPU 极简壳并写入子账号策略…" : "正在恢复该子账号的标准桌面策略…";
            CfgSub.Text = SafeDesktopHint.Text;

            var result = await Task.Run(() => SafeDesktopService.ApplyForUser(targetUserName, desired));

            if (result.Ok)
            {
                account.SafeDesktopEnabled = result.Enabled;
                ConfigStore.Save(App.Config);
                LogBus.Ok((result.Enabled ? "已启用安全桌面：" : "已关闭安全桌面：") + account.Caption, result.Message);
            }
            else
            {
                LogBus.Warn("安全桌面设置未生效：" + account.Caption, result.Message);
            }

            if (_editing?.Account.Id != targetAccountId) return;

            _loadingConfig = true;
            SafeDesktopCheck.IsChecked = result.Ok ? result.Enabled : account.SafeDesktopEnabled;
            SafeDesktopCheck.IsEnabled = SafeDesktopService.CanConfigureAccount(account, out _);
            SafeDesktopHint.Text = result.Message;
            CfgSub.Text = result.Message;
            _loadingConfig = false;
        }

        private static void TryRestoreSafeDesktopOnAccountRemoved(Account removed)
        {
            if (!removed.SafeDesktopEnabled || string.IsNullOrWhiteSpace(removed.UserName)) return;
            string bare = SessionService.BareName(removed.UserName);
            bool stillReferenced = App.Config.Accounts.Any(a =>
                a.SafeDesktopEnabled &&
                string.Equals(SessionService.BareName(a.UserName), bare, StringComparison.OrdinalIgnoreCase));
            if (stillReferenced) return;
            _ = Task.Run(() => SafeDesktopService.ApplyForUser(removed.UserName, enable: false));
        }

        private static void SelectByTag(ComboBox box, string tag)
        {
            foreach (var it in box.Items.OfType<ComboBoxItem>())
                if ((it.Tag as string) == tag) { box.SelectedItem = it; return; }
            if (box.Items.Count > 0) box.SelectedIndex = 0;
        }

        private void UpdateLanPairingEntry(Account account)
        {
            BtnPairLanAccount.Visibility = RdpConsole.UsesLocalSession(account) ? Visibility.Collapsed : Visibility.Visible;
            BtnPairLanAccount.Content = account.LanAgentBinding is { Length: 64 } ? "管理局域网代理配对" : "配对局域网代理";
            BtnPairLanAccount.ToolTip = "打开此账号的配对设置。在远端 Windows 会话手动运行已配对的代理。";
        }

        private void BtnPairLanAccount_Click(object sender, RoutedEventArgs e)
        {
            if (_editing?.Account is { } account && !RdpConsole.UsesLocalSession(account) &&
                App.Config.Accounts.Contains(account))
                MainWindowRef?.OpenLanPairing(account.Id);
        }

        private static int TagOf(ComboBox box, int fallback)
        {
            if (box.SelectedItem is ComboBoxItem it && it.Tag is string s && int.TryParse(s, out int v)) return v;
            return fallback;
        }

        // ── 配置操作 ─────────────────────────────────────────────────────────

        private void SaveConfig_Click(object sender, RoutedEventArgs e)
        {
            if (_editing is { } row) SaveEditedRdpAccount(row);
        }

        private bool SaveEditedRdpAccount(UserRow row, bool openingNative = false)
        {
            var a = row.Account;

            string login = (UserBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(login))
            {
                CfgSub.Text = "请先填写 Windows / RDP 登录名";
                UserBox.Focus();
                return false;
            }
            string host = (HostBox.Text ?? "").Trim();
            if (RdpSessionOperation.UsesLocalSession(host, AccountScope.IsLanAgentPaired(a)) && AccountScope.IsPrimaryUser(login))
            {
                CfgSub.Text = "主会话无需连接 RDP。";
                UserBox.Focus();
                return false;
            }
            string? fingerprint = a.RdpCertificateFingerprint;
            if (a.RdpBackend == RdpClientBackend.SoulLink && _supportsConfiguredRdpTargets)
            {
                fingerprint = NativeRdpTargetConfiguration.NormalizeFingerprint(NativeRdpFingerprintBox.Text);
                if (fingerprint == null && !string.IsNullOrWhiteSpace(NativeRdpFingerprintBox.Text))
                {
                    CfgSub.Text = "请填写远程 RDP 证书的 64 位十六进制 SHA-256 指纹。";
                    NativeRdpFingerprintBox.Focus();
                    return false;
                }
            }
            if (!LanAgentHost.CanEditPairedEndpoint(a, host, login))
            {
                CfgSub.Text = "更改远端地址或 Windows 登录名前，请先解除此账号的局域网配对。";
                BtnPairLanAccount.Focus();
                return false;
            }
            if (!openingNative || !string.Equals(login, a.EffectiveRdpUserName, StringComparison.Ordinal))
                a.UserName = login;
            a.RdpUserName = login;
            if (PasswordBox.Password.Length > 0)
            {
                ConfigStore.SetPassword(a, PasswordBox.Password);
            }
            PasswordBox.Password = "";
            a.DisplayName = (NameBox.Text ?? "").Trim();
            a.RdpHost = host;
            a.RdpPort = int.TryParse((PortBox.Text ?? "").Trim(), out int p) && p > 0 && p <= 65535 ? p : 3389;
            a.RdpCertificateFingerprint = fingerprint;

            string u = (UserBox.Text ?? "").Trim();
            a.RdpUserName = u.Length == 0 ? a.UserName : u;

            a.RdpWidth = int.TryParse((WidthBox.Text ?? "").Trim(), out int w) && w >= 200 && w <= 8192 ? w : 1280;
            a.RdpHeight = int.TryParse((HeightBox.Text ?? "").Trim(), out int h) && h >= 200 && h <= 8192 ? h : 720;
            if(a.RdpBackend!=RdpClientBackend.SoulLink)
                a.RdpColorDepth = TagOf(DepthCombo, 32);
            SaveScaleChoice(a);
            if (AutoDiscCheck.IsEnabled && RdpConsole.UsesLocalSession(a)) a.RdpAutoDisconnect = AutoDiscCheck.IsChecked == true;
            a.RdpPerformanceMode = TagOf(PerformanceCombo, 3);
            a.RdpNetworkConnectionType = TagOf(NetworkCombo, 6);
            a.RdpAudioMode = TagOf(AudioCombo, 0);
            int keyboardMode = TagOf(KeyboardCombo, 1);
            bool keyboardChanged = a.RdpKeyboardHookMode != keyboardMode;
            a.RdpKeyboardHookMode = keyboardMode;
            a.RdpAudioCapture = AudioCaptureCheck.IsChecked == true;
            a.RdpRedirectClipboard = ClipboardCheck.IsChecked == true;
            a.RdpRedirectPrinters = PrintersCheck.IsChecked == true;
            a.RdpRedirectSmartCards = SmartCardsCheck.IsChecked == true;
            a.RdpRedirectPorts = PortsCheck.IsChecked == true;
            a.RdpRedirectDrives = DrivesCheck.IsChecked == true;

            ConfigStore.Save(App.Config);
            UpdateLanPairingEntry(a);
            _loadingConfig = true;
            RefreshSafeDesktopControl(a);
            _loadingConfig = false;
            bool keyboardApplied = ApplyToOpenConsoles(row, keyboardChanged);
            RebuildUserList();
            RenderTabs();
            LogBus.Ok("已保存 " + a.Caption + " 的配置", keyboardApplied
                ? "连接参数需要重连后生效" : "连接参数和 Windows 组合键需要重连后生效");
            return true;
        }

        /// <summary>删除一个用户配置（右键菜单与按钮共用）。</summary>
        private void RemoveUser(UserRow row)
        {
            if (!Dialogs.RemoveConnection(row.Account)) return;
            TryRestoreSafeDesktopOnAccountRemoved(row.Account);
            OnAccountsRemoved(row.Account);
            LogBus.Ok("已移除配置：" + row.Account.Caption + "（Windows 账户未删除）");
            Dialogs.OfferRemovedAccountCleanup(row.Account.UserName, row.Account);
        }

        internal void OnAccountsRemoved(params Account[] removed)
        {
            bool showConfig = false;
            foreach (var account in removed)
            {
                if (App.Config.Accounts.Contains(account)) continue;
                if (!App.Config.Accounts.Any(other => other.Id == account.Id))
                {
                    _openedIds.Remove(account.Id);
                    _checkedIds.Remove(account.Id);
                    _deployHandled.Remove(account.Id);
                    _sessionSeen.Remove(account.Id);
                    _loginRequested.Remove(account.Id);
                }
                var row = _rows.FirstOrDefault(candidate => ReferenceEquals(candidate.Account, account));
                if (row == null) continue;
                try { row.Console?.Dispose(); } catch { }
                RemoveTile(row);
                if (ReferenceEquals(_viewing, row))
                {
                    _viewing = null;
                    showConfig = true;
                }
                if (ReferenceEquals(_editing, row)) _editing = null;
                _rows.Remove(row);
            }
            if (showConfig)
            {
                ShowConfigPage();
                return;
            }
            RebuildUserList();
            RenderTabs();
        }

        private void RemoveUser_Click(object sender, RoutedEventArgs e)
        {
            if (_editing is { } row) RemoveUser(row);
        }

        private void BtnOpenView_Click(object sender, RoutedEventArgs e)
        {
            if (_editing is not { } row) return;
            if (row.Account.RdpBackend == RdpClientBackend.SoulLink && !_isMainQaView &&
                !SaveNativeLoginEditsIfNeeded(row)) return;
            if (_generalSettingsInSidebar && !IsVisible) MainWindowRef?.NavigateTo("console");
            _ = OpenManualViewAsync(row);
        }

        private bool SaveNativeLoginEditsIfNeeded(UserRow row)
        {
            string host = HostBox.Text.Trim();
            if (string.IsNullOrEmpty(host) || Uri.CheckHostName(RdpSessionOperation.NormalizeHost(host)) == UriHostNameType.Unknown)
            {
                CfgSub.Text = "请填写有效的 RDP 地址。";
                HostBox.Focus();
                return false;
            }
            if (!int.TryParse(PortBox.Text, out int port) || port is < 1 or > 65535)
            {
                CfgSub.Text = "请填写 1 至 65535 的 RDP 端口。";
                PortBox.Focus();
                return false;
            }
            var account = row.Account;
            var fingerprint = NativeRdpTargetConfiguration.NormalizeFingerprint(NativeRdpFingerprintBox.Text);
            if (_supportsConfiguredRdpTargets &&
                !RdpSessionOperation.UsesLocalSession(host, AccountScope.IsLanAgentPaired(account)) && fingerprint == null)
            {
                CfgSub.Text = "请填写远程 RDP 证书的 64 位十六进制 SHA-256 指纹。";
                NativeRdpFingerprintBox.Focus();
                return false;
            }
            if (host == account.RdpHost && port == account.RdpPort &&
                (!_supportsConfiguredRdpTargets || fingerprint == account.RdpCertificateFingerprint) &&
                UserBox.Text.Trim() == account.EffectiveRdpUserName && PasswordBox.Password.Length == 0 &&
                WidthBox.Text.Trim() == account.RdpWidth.ToString() && HeightBox.Text.Trim() == account.RdpHeight.ToString())
                return true;
            return SaveEditedRdpAccount(row, openingNative: true);
        }

        private bool _openingSelectedRdpViews;

        private async void BtnOpenSelected_Click(object sender, RoutedEventArgs e) => await OpenSelectedRdpViewsAsync();

        internal async Task OpenSelectedRdpViewsAsync()
        {
            if (_openingSelectedRdpViews || RdpSessionOperation.IsDesktopExiting) return;
            RefreshRdpAccountProjection();
            var targets = _rows.Where(row => IsRdpOpenSelected(row.Account.Id))
                .Select(row => (Row: row, Account: row.Account)).ToArray();
            if (targets.Length == 0)
            {
                UpdateOpenSelectedButton();
                Dialogs.Info("所选用户的连接配置已不可用，请重新勾选。", "无法打开画面");
                return;
            }
            _openingSelectedRdpViews = true;
            UpdateOpenSelectedButton();
            var failures = new List<string>();
            try
            {
                if (_generalSettingsInSidebar && !IsVisible) MainWindowRef?.NavigateTo("console");
                foreach (var (row, account) in targets)
                {
                    if (RdpSessionOperation.IsDesktopExiting) break;
                    if (await TryOpenManualViewAsync(row, account) is { } failure)
                        failures.Add(account.Caption + "：" + failure);
                }
                if (failures.Count != 0 && !RdpSessionOperation.IsDesktopExiting)
                    Dialogs.Info(string.Join(Environment.NewLine, failures), "所选画面的打开结果");
            }
            finally
            {
                _openingSelectedRdpViews = false;
                UpdateOpenSelectedButton();
            }
        }

        /// <summary>创建一个用户对应的 RdpConsole（尚未连接）。</summary>
        public static event Action? GlobalSettingsChanged;
        public static void NotifyGlobalSettingsChanged() => GlobalSettingsChanged?.Invoke();

        private void InitializeConsole(UserRow row)
        {
            GlobalSettingsChanged -= OnGlobalSettingsChanged;
            GlobalSettingsChanged += OnGlobalSettingsChanged;
            var c = new RdpConsole();
            c.BindAccount(row.Account);
            c.SetFreeRdpHostFullScreen(_isFullScreen);
            c.RelayFullScreenHotkey += (source, mouse, exitOnly) =>
            {
                if (!exitOnly || _isFullScreen)
                    QueueFullScreenHotkey(source, mouse, exitOnly);
            };
            c.FreeRdpStateChanged += console => OnFreeRdpStateChanged(row, console);
            c.InputActivity += (_, t) =>
                Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(row, _viewing)) return;
                    // 接管状态由保护层直接驱动，这里不再用一次性文字覆盖它
                });
            c.InputModeChanged += (_, m) =>
                Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(row, _viewing)) return;
                    RefreshLocalRdpInput();
                    if (_escapePress is { } pending && pending.Looking != c.IsLooking) CancelRdpEscape();
                    ApplyModeUi(m);
                });
            // ★★ 用户点了这个 RDP 画面 → 当拍切焦点。★★
            //
            //   RdpConsole 在 WM_MOUSEACTIVATE 里抛 ShieldClicked，这是"点击落到画面里"
            //   的唯一可靠通知：原生窗口会吞掉鼠标消息，WPF 的格子 Border 收不到点击。
            //
            //   原代码**从未订阅过这个事件**，于是：
            //     · 开启保护层时：靠 EnterTakeover → _shieldReleased=true → FollowRdpFocus
            //       轮询补救，所以看起来正常；
            //     · 未开启保护层时：ShieldActive=false，_shieldReleased 永远是 false，
            //       FollowRdpFocus 那条补救路径根本不执行 ——
            //       表现就是「双列模式下点画面，焦点框不跟着切」（用户实测）。
            //
            //   这里直接订阅，两种状态都走同一条路径，不再依赖保护层是否开启。
            c.ShieldClicked += _ =>
                Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        // ★★ 这里**不能**用 "row 是不是 _viewing" 来过滤。★★
                        //
                        //   row 是这个 RdpConsole 所属的账号；用户点"另一个"画面时，
                        //   row 是新画面而 _viewing 还是旧的 —— 那条判断会把
                        //   "切到另一个画面"这种**最需要处理**的情况直接挡掉，
                        //   于是 _focusTile 永远不变、紫框永远不动。
                        //   这是 2.17.5 里"点画面切不了焦点"的真实根因。
                        //
                        //   正确的过滤是「本页是否可见」，而不是比对账号身份。

                        // 单画面下点击画面不需要切焦点（本来就只有它一个）
                        if (CurrentLayoutMode == ConsoleLayoutMode.Single) return;

                        // 页面不可见时（切到别的导航页）不抢焦点
                        if (!IsVisible) return;

                        // ★ 锁定态点击不在这里切焦点。
                        //   Tile 的 MouseLeftButtonUp → EnterTakeover 已完成
                        //   「置锁存 → 解锁全部 → 切焦点」，顺序经实测固定，
                        //   这里再切一次会和它打架（Tiles.cs 第 140 行的老坑）。
                        //   本订阅只负责"保护层未启用"的情况。
                        if (c.ShieldLocked) return;

                        // 已经是焦点格：不用动
                        var tile = _tiles.FirstOrDefault(t => ReferenceEquals(t.Row, row));
                        if (tile != null && ReferenceEquals(tile, _focusTile)) return;

                        SetFocus(row, reason: "native-click");
                    }
                    catch (Exception ex) { App.AppendErrorLog("ShieldClicked", ex); }
                });

            // 光标移出画面 → 重新挂保护层
            c.ShieldRearmRequested += _ =>
                Dispatcher.InvokeAsync(() => { if (ReferenceEquals(row, _viewing)) RearmShield(); });
            // 进入自由视角 → 隐藏保护层；退出 → 复位后重新挂上
            c.ShieldVisibleRequested += (_, visible) =>
                Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(row, _viewing) || c.IsLooking == visible) return;

                    // ★★ 3.2.6：自由视角切换后**重挂全屏热键钩子** ★★
                    //   实测故障：全屏 → 开自由视角 → 关自由视角 → F11 再也退不出。
                    //   原因：自由视角会改变焦点归属（RDP 子 HWND / 目标会话接收器
                    //   参与抢键），本机 LL 钩子的先后顺序被打乱，虽然 IsHooked 仍为
                    //   true，但回调不再命中原有热键。
                    //   Windows 的 LL 钩子链按安装顺序排队，重挂才能回到链首
                    //   （LowLevelKeyboardHook.Rearm 的注释也是这个意思）。
                    try { RearmFullScreenHooks(); } catch { }

                    if (!visible)
                    {
                        UpdateShield();
                        if (Window.GetWindow(this)?.IsActive == true) c.ForceKeyboardFocus();
                        return;
                    }
                    // 退出自由视角：视为"操作完毕"，重新进入需点击状态
                    SetShieldReleased(false);
                    UpdateShield();
                });

            // ★ 重新上锁以「画布范围」为准，不是单个 RDP 画面的矩形。
            c.CanvasScreenRectProvider = CanvasScreenRect;

            // ★ 恢复原生窗口位置时，用该 Console 所在格子的屏幕矩形当唯一来源。
            //   绝不能读宿主自己的 PointToScreen —— 它被移到屏幕外后会算出屏幕外坐标。
            var ownerRow = row;
            c.HostScreenRectProvider = () => TileScreenRect(ownerRow);

            // ★ 连接状态变化必须触发重排。
            //   Tile 的可见性由 IsConnected 决定，而连接是异步完成的。
            //   只在 ShowViewPageAsync 里排一次布局，会出现"连接完成时那次布局还看不到它，
            //   之后再没人排"→ 格子永远 Collapsed → RDP 原生窗口停在 (0,0) 不可见。
            c.ConnectionChanged += (_, connected) =>
                Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (!_initialized) return;
                        if (!ReferenceEquals(row.Console, c)) return;
                        PublishRdpViewStatus(row);
                        if (ReferenceEquals(row, _viewing))
                        {
                            if (connected) RearmFullScreenHooks();
                            else ReleaseLocalRdpInput();
                        }
                        Debug("连接状态变化 → 重排：" + ownerRow.Account.Caption
                              + " connected=" + connected);
                        ApplyLayout();
                        RefreshRemoteViewportMask();
                        if (connected) SyncNativeVisibility();
                    }
                    catch { }
                });
            c.RemoteMaskLoginChanged += () =>
                Dispatcher.InvokeAsync(() =>
                {
                    if (ReferenceEquals(row.Console, c)) RefreshRemoteViewportMask();
                });

            row.Console = c;
            if (ReferenceEquals(_viewing, row)) RefreshLocalRdpInput();
        }

        /// <summary>
        /// 新增一个用户配置条目（不是从在线会话里挑，用户明确要求过）。
        /// 新建后直接进入编辑态，填完保存即可。
        /// </summary>
        private void BtnAddUser_Click(object sender, RoutedEventArgs e)
        {
            var account = new Account
            {
                UserName = "新用户",
                DisplayName = "新用户",
                SortOrder = App.Config.Accounts.Count + 1,
                RdpHost = "127.0.0.3",
                RdpPort = 3389,
                RdpUserName = ""
            };

            App.Config.Accounts.Add(account);
            ConfigStore.Save(App.Config);

            // 重建列表并选中新条目 → 右侧展开空白配置
            var row = new UserRow { Account = account };
            _rows.Add(row);
            _editing = row;
            RebuildUserList();

            // 确保右侧是配置页（不是画面页）
            if (_viewing != null) { _viewing = null; ShowConfigPage(); }

            if (_generalSettingsInSidebar) MainWindowRef?.OpenRdpUserSettings(row.Account.Id);
            // 焦点放到用户名输入框
            Dispatcher.InvokeAsync(() =>
            {
                NameBox?.Focus();
                NameBox?.SelectAll();
            }, System.Windows.Threading.DispatcherPriority.Background);

            LogBus.Info("已新增用户配置，填写后点「保存配置」");
        }

        // ── 画面工具栏 ───────────────────────────────────────────────────────

        // Full-screen viewers can also switch between pointer mode and free look from their menu.
        private void BtnFullScreenGameMode_Click(object sender, RoutedEventArgs e)
        {
            var console = _viewing?.Console;
            if (console == null) { LogBus.Warn("自由视角", "先打开一个用户画面"); return; }
            console.SetInputMode(console.InputMode == ConsoleInputMode.FreeLook
                ? ConsoleInputMode.Pointer : ConsoleInputMode.FreeLook);
        }

        private void ApplyModeUi(ConsoleInputMode mode)
        {
            string hk = _viewing?.Console?.ToggleHotkey ?? "Ctrl+Alt+Q";
            string modeText = mode == ConsoleInputMode.FreeLook ? "切换到桌面模式" : "自由视角";
            if (BtnFullScreenGameMode != null) BtnFullScreenGameMode.Content = modeText;
            bool relativeReady = _viewing?.Console?.IsConnected == true && _viewing?.Console?.Input?.Relay.IsConnected == true;
            bool modeEnabled = mode == ConsoleInputMode.FreeLook || relativeReady;
            if (BtnFullScreenGameMode != null) BtnFullScreenGameMode.IsEnabled = modeEnabled;
            string modeTip = mode == ConsoleInputMode.FreeLook
                ? "退出自由视角（也可按 " + hk + "）"
                : relativeReady ? "进入自由视角（" + hk + " 也可切换）" : "相对输入未就绪；等待注入就绪后可进入";
            if (BtnFullScreenGameMode != null) BtnFullScreenGameMode.ToolTip = modeTip;
            if (mode == ConsoleInputMode.FreeLook)
            {
                if (ModeLabel != null) ModeLabel.Text = "自由视角";
                if (ModeDot != null) ModeDot.Fill = UiBrush.Get("DesktopAccent");
                if (ModeIndicator != null)
                {
                    ModeIndicator.Background = UiBrush.Get("DesktopAccent", 0x2E);
                    ModeIndicator.BorderBrush = UiBrush.Get("DesktopAccent", 0x77);
                }
                RefreshInputIndicator();
            }
            else
            {
                if (ModeLabel != null) ModeLabel.Text = "桌面模式";
                if (ModeDot != null) ModeDot.Fill = UiBrush.Get("TextSecondary");
                if (ModeIndicator != null)
                {
                    ModeIndicator.Background = UiBrush.Get("TextPrimary", 0x14);
                    ModeIndicator.BorderBrush = UiBrush.Get("TextPrimary", 0x28);
                }
                RefreshInputIndicator();
            }
        }

        /// <summary>构造/同步期间屏蔽工具栏灵敏度滑块的写回，避免把默认值覆盖掉已保存的设置。</summary>
        private bool _suppressSensSave;

        private void OnGlobalSettingsChanged()
        {
            try
            {
                RefreshLocalRdpInput();
                foreach (var row in _rows) row.Console?.RefreshFreeRdpInteractionProtection();
                HotkeyBtn.SetSpec(HotkeySpec.ParseRdpHotkey(App.Config.Settings.LockHotkey, "Ctrl+Alt+Q"));
                _suppressSensSave = true;
                SensSlider.Value = App.Config.Settings.LookSensitivity;
                SensText.Text = App.Config.Settings.LookSensitivity.ToString("0.0") + "x";
                if (_viewing?.Console != null) ApplyModeUi(_viewing.Console.InputMode);
            }
            finally { _suppressSensSave = false; }
        }

        private void SensSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SensText == null) return;
            double v = Math.Round(e.NewValue, 1);
            SensText.Text = v.ToString("0.0") + "x";
            if (_suppressSensSave) return;

            if (_viewing?.Console != null) _viewing.Console.LookSensitivity = v;
            try { App.Config.Settings.LookSensitivity = v; ConfigStore.Save(App.Config); } catch { }
            GlobalSettingsChanged?.Invoke();
        }

        private void OnHotkeyRecorded(HotkeySpec? spec)
        {
            if (spec == null || spec.IsBareEscape) return;
            var c = _viewing?.Console;
            if (c == null) { LogBus.Warn("自由视角", "先打开一个用户画面"); return; }
            App.Config.Settings.LockHotkey = spec.ToString();
            try { ConfigStore.Save(App.Config); } catch { }
            // 与通用设置相同：所有已打开控制台实时更新，而不是只改当前实例。
            foreach (Window window in Application.Current.Windows)
                ApplyHotkeyToVisualTree(window, spec.ToString());
            HotkeyBtn.SetSpec(spec);
            LogBus.Info("自由视角", "热键已实时生效 → " + spec.ToString());
        }

        private static void ApplyHotkeyToVisualTree(DependencyObject root, string hotkey)
        {
            if (root is RdpConsole console) console.ToggleHotkey = hotkey;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                ApplyHotkeyToVisualTree(VisualTreeHelper.GetChild(root, i), hotkey);
        }

        private async void BtnReconnect_Click(object sender, RoutedEventArgs e) => await ReconnectViewedAsync();

        private async Task ReconnectViewedAsync()
        {
            var row = _viewing;
            if (row != null && AccountScope.IsPrimaryUser(row.Account)) return;
            if(row!=null && !RdpBackendPolicy.UsesLegacy(row.Account))
            {
                if(_nativeTabs.TryGetValue(row.Account.Id,out var native) && OwnsNativeTab(native) && native.Live is {} live)
                {
                    await live.ReconnectAsync();
                    return;
                }
                LogBus.Warn("未重连现有画面",RdpBackendPolicy.ManualRequired);
                return;
            }
            if (row?.Console is not { } console || !_manualReconnects.Add(row)) return;
            try
            {
                SetBusyVisible(true, "正在重连…");
                if (!UseInlineConnectionStatus && _busyReconnectButton != null)
                    _busyReconnectButton.Visibility = Visibility.Collapsed;
                if (RdpConsole.UsesLocalSession(row.Account))
                {
                    var result = await RunSessionOpCoreAsync(row.Account.UserName, FlowRunner.SessionOpKind.Reconnect,
                        0, row.Account.Id, () => ReferenceEquals(row, _viewing) && ReferenceEquals(console, row.Console),
                        expectedLogoffStamp: null, restart: false);
                    if (!result.ok && ReferenceEquals(row, _viewing)) ShowBusyError(result.msg);
                    return;
                }
                await console.DisconnectForReconnectAsync();
                if (ReferenceEquals(row, _viewing) && ReferenceEquals(console, row.Console))
                    await ConnectAsync(row);
            }
            catch (Exception ex)
            {
                ApplicationLog.Write("RDP", $"画面重连失败 · {ex.GetType().Name}", row.Account.UserName);
                if (ReferenceEquals(row, _viewing)) ShowBusyError("画面重连失败，请重试。");
            }
            finally { _manualReconnects.Remove(row); }
        }

        /// <summary>
        /// P0-C（2026-11-24）：显式「全部重投」。
        /// 清空投送记录 + 稳定期计时 + 登录尝试记录，然后立刻重扫一遍。
        /// 用户此前唯一自救方式是点单行「打开画面」（会触发该行重连），但界面没告诉他这能修复；
        /// 这里给一个全局按钮，一屏内让所有自动连接账号重新走投送。
        /// </summary>
        private async void BtnRedeployAll_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _deployHandled.Clear();
                _sessionSeen.Clear();
                _loginRequested.Clear();
                Debug("全部重投：已清空投送记录，正在重新扫描");
                await ScanAndDeployAsync();
            }
            catch (Exception ex) { Debug("全部重投异常：" + ex.Message); }
        }

        /// <summary>
        /// 注销用户并关闭其所有程序。
        /// ★ 这是不可恢复操作，必须二次确认，并且明确告诉用户会丢什么。
        /// </summary>
        private async void BtnLogoff_Click(object sender, RoutedEventArgs e)
        {
            var row = _viewing;
            if (row == null || _logoffInProgress) return;
            // No native tab, including one without exact Windows evidence,
            // can fall through to the legacy account-name lookup.
            if(HasNativeTab(row)) { await RequestNativeViewLogoffAsync(row); return; }
            if (!RdpConsole.UsesLocalSession(row.Account)) return;
            var target = ModuleMessaging.RdpTarget.From(row.Account);
            if (!RdpSessionOperation.IsLocalHost(target.Host) || AccountScope.IsPrimaryUser(row.Account))
            {
                LogBus.Error("注销失败", "无法核实本机非控制台 RDP 会话。");
                return;
            }
            _logoffInProgress = true;
            BtnLogoff.IsEnabled = MoreViewLogoff.IsEnabled = false;

            RdpSessionOperation.Session? s = null;
            try
            {
                var result = RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId);
                s = result.session;
                if (result.error != null) LogBus.Error("注销前读取会话失败", result.error);
            }
            catch (Exception ex)
            {
                LogBus.Error("注销前读取会话失败", ex.Message);
            }
            if (s == null)
            {
                // 没有可确认的有效会话时，注销按钮只关闭画面，不执行 logoff。
                CloseViewPage(row);
                _logoffInProgress = false;
                RefreshViewLogoffAffordance();
                return;
            }

            var confirm = new LogoffConfirmWindow(row.Account.Caption, row.Account.UserName, s.Id)
            {
                Owner = Window.GetWindow(this)
            };
            if (confirm.ShowDialog() != true)
            {
                _logoffInProgress = false;
                RefreshViewLogoffAffordance();
                return;
            }

            ViewOps.IsEnabled = false;
            LogoffTransitionWindow? transition = null;
            try
            {
                // 独立 HWND 才能盖住 RDP 空域；先淡入，再断开和销毁控件，遮住默认白底。
                transition = new LogoffTransitionWindow(ViewportHost, row.Account.Caption, () => ReferenceEquals(_viewing, row));
                await transition.FadeInAsync();
                bool Allowed() => _rows.Contains(row) && ReferenceEquals(_viewing, row) &&
                    App.Config.Accounts.Any(account => ReferenceEquals(account, row.Account)) && ModuleMessaging.RdpTarget.From(row.Account) == target;
                var (ok, msg) = await RdpSessionOperation.LogoffLocalAsync(s, Allowed);
                if (!ok) throw new InvalidOperationException(msg);

                try { row.Console?.SetInputMode(ConsoleInputMode.Pointer); } catch { }
                try { row.Console?.Disconnect(); } catch { }
                LogBus.Ok("已注销 " + row.Account.Caption, msg);

                // 过场仍盖住画面时销毁 RDP，避免露出 WindowsFormsHost 白底。
                _openedIds.Remove(row.Account.Id);
                RemoveTile(row);
                try { row.Console?.Dispose(); } catch { }
                row.Console = null;
                RecreateShieldAfterConsoleDisposal();
                if (ReferenceEquals(_viewing, row))
                {
                    _viewing = null;
                    SetBusyVisible(false);
                    ShowConfigPage();
                }
                transition.SetCompleted(row.Account.Caption);
                await Task.Delay(220);
            }
            catch (Exception ex)
            {
                LogBus.Error("注销失败", ex.Message);
                LogBus.Error("注销失败", ex.Message);
            }
            finally
            {
                if (transition != null) await transition.FadeOutAndCloseAsync();
                _logoffInProgress = false;
                ViewOps.IsEnabled = true;
                RefreshViewLogoffAffordance();
            }

            RebuildUserList();
            RenderTabs();
        }

        private void CloseViewPage(UserRow row)
        {
            if(CloseNativeTab(row))
            {
                if(ReferenceEquals(_viewing,row))ShowConfigPage();
                else RenderTabs();
                return;
            }
            try { row.Console?.SetInputMode(ConsoleInputMode.Pointer); } catch { }
            try { row.Console?.Disconnect(); } catch { }
            if (ReferenceEquals(_viewing, row)) SetBusyVisible(false);
            _openedIds.Remove(row.Account.Id);
            RemoveTile(row);
            try { row.Console?.Dispose(); } catch { }
            row.Console = null;
            RecreateShieldAfterConsoleDisposal();
            if (ReferenceEquals(_viewing, row))
            {
                _viewing = null;
                ShowConfigPage();
            }
            RebuildUserList();
            RenderTabs();
        }

        private void BtnDisconnect_Click(object sender, RoutedEventArgs e)
        {
            if (_viewing == null) return;
            CloseViewPage(_viewing);
        }

        /// <summary>从「在线会话」页加一个用户进来。</summary>
        public async Task AddSessionAsync(SessionInfo session)
        {
            if (AccountScope.IsPrimaryUser(session.UserName)) return;
            var account = App.Config.Accounts.FirstOrDefault(x =>
                RdpConsole.UsesLocalSession(x) && string.Equals(x.UserName, session.UserName, StringComparison.OrdinalIgnoreCase));
            if (account == null)
            {
                account = new Account
                {
                    UserName = session.UserName,
                    RdpUserName = session.UserName,
                    DisplayName = session.UserName,
                    RdpHost = session.Id > 1 && session.Id < 10 ? "127.0.0." + session.Id : "127.0.0.3"
                };
                App.Config.Accounts.Add(account);
                ConfigStore.Save(App.Config);
            }
            Activate();
            var row = _rows.FirstOrDefault(r => r.Account.Id == account.Id);
            if (row != null) { _editing = row; RebuildUserList(); if (_generalSettingsInSidebar) MainWindowRef?.OpenRdpUserSettings(row.Account.Id); }
        }

        public void RefreshBadges() { RenderTabs(); UpdateLayoutUi(); }

        /// <summary>
        /// 会话操作（自动化执行器桥接，3.3.49）。
        /// 由 FlowRunner.SessionOpBridge 调用；目标账号按用户名匹配行。
        /// ★ 必须在 UI 线程上执行（RDP 控件/切画面都要求 UI 线程）。
        /// </summary>
        public Task<(bool ok, string msg)> RunSessionOpAsync(string userName, SoulLink.Services.FlowRunner.SessionOpKind kind, int waitSeconds,
            string? targetId = null, Func<bool>? authorize = null, string? expectedLogoffStamp = null)
            => QueueSessionOperation(userName, kind, waitSeconds, targetId, authorize, expectedLogoffStamp, restart: false);

        internal Task<(bool ok, string msg)> RestartSessionAsync(string userName, string targetId,
            Func<bool> authorize, string expectedLogoffStamp)
            => QueueSessionOperation(userName, FlowRunner.SessionOpKind.Logoff, 0, targetId, authorize, expectedLogoffStamp, restart: true);

        private Task<(bool ok, string msg)> QueueSessionOperation(string userName, FlowRunner.SessionOpKind kind, int waitSeconds,
            string? targetId, Func<bool>? authorize, string? expectedLogoffStamp, bool restart)
        {
            var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            async void Work()
            {
                try { tcs.TrySetResult(await RunSessionOpCoreAsync(userName, kind, waitSeconds, targetId, authorize, expectedLogoffStamp, restart)); }
                catch (Exception ex) { tcs.TrySetResult((false, "异常：" + ex.Message)); }
            }
            if (Dispatcher.CheckAccess()) Work();
            else Dispatcher.BeginInvoke(new Action(Work));
            return tcs.Task;
        }

        private async Task<(bool ok, string msg)> RunSessionOpCoreAsync(string userName, SoulLink.Services.FlowRunner.SessionOpKind kind, int waitSeconds,
            string? targetId, Func<bool>? authorize, string? expectedLogoffStamp, bool restart)
        {
            if (string.IsNullOrWhiteSpace(userName)) return (false, "会话操作缺少目标账号");
            if (!RdpSessionOperation.IsAuthorized(authorize)) return (false, "会话授权已变更。");
            if (_rows.Count == 0) RebuildUserList();
            var matchingRows = _rows.Where(r => targetId != null
                ? r.Account.Id == targetId && r.Account.UserName == userName
                : string.Equals(SessionService.BareName(r.Account.UserName), SessionService.BareName(userName), StringComparison.OrdinalIgnoreCase)).ToList();
            if (matchingRows.Count > 1) return (false, "有同名账号，请指定目标账号配置。");
            var row = matchingRows.FirstOrDefault();
            if (row == null) return (false, "找不到账号「" + userName + "」的画面行");
            if(!RdpBackendPolicy.UsesLegacy(row.Account) && (kind!=FlowRunner.SessionOpKind.Logoff || restart))
                return (false,RdpBackendPolicy.ManualRequired);
            var selectedBackend=row.Account.RdpBackend;
            var target = ModuleMessaging.RdpTarget.From(row.Account);
            bool Allowed() => RdpSessionOperation.IsAuthorized(authorize) && _rows.Contains(row) &&
                App.Config.Accounts.Any(account => ReferenceEquals(account, row.Account)) &&
                row.Account.RdpBackend==selectedBackend &&
                ModuleMessaging.RdpTarget.From(row.Account) == target && AccountScope.IsAllowed(row.Account);

            bool paired = AccountScope.IsLanAgentPaired(row.Account);
            return await WithSessionOperationAsync(target, paired, async () =>
            {
                if (!Allowed()) return (false, "会话授权或目标配置已变更。");
                if (restart && (paired || targetId == null || kind != FlowRunner.SessionOpKind.Logoff || string.IsNullOrEmpty(expectedLogoffStamp)))
                    return (false, "无法核实本机 RDP 登录，未执行重启。");
                if (!paired && (AccountScope.IsPrimaryUser(row.Account) || target.Id == PrimarySessionRemote.AccountId))
                    return (false, "不能对物理主会话执行此操作。");
                if (!paired && !RdpSessionOperation.IsLocalHost(target.Host))
                    return (false, "无法核实该远端主机。请先为此账号配对目标电脑的手动代理。");
                if (!paired && kind == FlowRunner.SessionOpKind.Reconnect)
                    return await ShowViewPageAsync(row, Allowed, reconnectLocal: true);

                RdpSessionOperation.Session? session = null;
                if (!paired)
                {
                    var local = RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId);
                    if (local.error != null) return (false, local.error);
                    session = local.session;
                }

                if (kind == FlowRunner.SessionOpKind.Login && row.Console?.IsConnected == true)
                {
                    if (!row.Console.MatchesConnectedTarget(row.Account))
                        return (false, "当前画面仍使用旧的连接配置，请先手动重新连接。");
                    if (targetId != null && !paired && session is not { State: "Active" })
                        return (false, "尚未核实目标 Windows 会话已连接，请重新连接 RDP。");
                    return (true, "会话「" + row.Account.Caption + "」的 RDP 画面已连接。");
                }

                if (targetId == null && kind == FlowRunner.SessionOpKind.Login && session is { State: "Active" })
                    return (true, "会话「" + userName + "」已上线（会话 " + session.Id + "）。");

                if (kind == FlowRunner.SessionOpKind.Logoff)
                {
                    bool requireCompletion = expectedLogoffStamp != null;
                    if (requireCompletion && ModuleMessaging.RdpLogoffStamp(target, session) != expectedLogoffStamp)
                        return (false, restart ? "目标 Windows 登录已变化，请重新发送「重启RDP」。"
                            : "目标 Windows 会话已变化，请重新发送「注销RDP」。");
                    if (paired)
                    {
                        var result = await LanAgentHost.LogoffRdpAsync(row.Account, target, () => Dispatcher.Invoke(Allowed));
                        if (!result.Ok) return (false, result.Message);
                        if (Allowed()) CloseViewPage(row);
                        return requireCompletion
                            ? (false, "目标电脑已接受注销请求，暂无法确认会话是否已退出。")
                            : (true, result.Message);
                    }
                    if (session == null) return restart ? (false, "原 Windows 登录已退出，未执行重启。")
                        : (true, "会话「" + row.Account.Caption + "」已退出，无需注销。");
                    if (restart)
                    {
                        return await RdpSessionOperation.RestartLocalAsync(session, Allowed,
                            () => RdpSessionOperation.LogoffLocalAsync(session, Allowed, requireCompletion: true),
                            anyLogin => RdpSessionOperation.FindLocal(target.User, target.Login, anyLogin ? 0 : target.SessionId),
                            async () =>
                            {
                                // A fast relogin can happen between scans. The old login's delivery mark must not block the new relay.
                                _deployHandled.Remove(target.Id);
                                _sessionSeen.Remove(target.Id);
                                CloseViewPage(row);
                                return await ConnectOnUiAsync(row, Allowed);
                            }, row.Account.Caption);
                    }
                    var resultLocal = await RdpSessionOperation.LogoffLocalAsync(session, Allowed, requireCompletion);
                    if (resultLocal.ok && Allowed()) CloseViewPage(row);
                    if (requireCompletion && resultLocal.ok) return (true, "会话「" + row.Account.Caption + "」已注销。");
                    return resultLocal;
                }

                if (kind == FlowRunner.SessionOpKind.Reconnect)
                {
                    if (!Allowed()) return (false, "会话授权已变更。");
                    if (row.Console is { } console) await console.DisconnectForReconnectAsync();
                }
                var connected = await ConnectOnUiAsync(row, Allowed, session);
                if (!connected.ok) return connected;
                if (targetId == null && waitSeconds > 0 && !paired && kind == FlowRunner.SessionOpKind.Login)
                {
                    var confirmed = RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId);
                    if (confirmed.session is { State: "Active" } online)
                        return (true, "会话「" + userName + "」已上线（会话 " + online.Id + "）。");
                }
                return (true, "会话「" + row.Account.Caption + "」的 RDP 画面已连接。");
            });
        }


        public void DisposeConsoles()
        {
            RecordingSettingsChanged -= OnRecordingSettingsChanged;
            DetachRdpWindowState();
            StopCaptureWatch();
            CloseAllNativeTabs();
            foreach (var r in _rows) { try { r.Console?.Dispose(); } catch { } }
            _rows.Clear();
            foreach (var t in _tiles.ToList())
            {
                try { TileHost.Children.Remove(t.Shell); } catch { }
            }
            _tiles.Clear();
            _focusTile = null;
        }

        // ══════════════════════════════════════════════════════════════════
        // 全屏模式（方案 B：顶部菜单自动出现，占真实行高，不是浮层）
        //
        // ★ 设计要点（都是实测约束）：
        //   ① 全屏不启用保护层 —— 用户全屏就是为了打游戏。
        //   ② 菜单**不能是浮层**：RDP 是 DirectComposition 表面，
        //      任何分层窗口压上去都会让那块区域退出硬件合成 → 变黑。
        //      所以菜单占真实 Grid 行，RDP 同步缩小。
        //   ③ 平时菜单高度为 0（画面满屏），鼠标移到顶部才撑开。
        //   ④ 切到别的应用**不退出全屏**（用户明确要求）。
        //   ⑤ 前台画面可用快捷键退出，也可从顶部菜单退出。
        // ══════════════════════════════════════════════════════════════════

        /// <summary>全屏菜单顶部热区高度（DIP）。</summary>
        private const double FullScreenHotZone = 24;

        private System.Windows.Threading.DispatcherTimer? _fullScreenMenuWatch;
        private DateTime _fullScreenMenuHideAt = DateTime.MinValue;
        private bool _fullScreenMenuVisible;
        private FsNative.WindowPlacement _preFullScreenPlacement;
        private WindowStyle _preFullScreenStyle = WindowStyle.None;
        private ResizeMode _preFullScreenResize = ResizeMode.CanResize;
        private Thickness _preFullScreenMargin;
        private Thickness _preFullScreenResizeBorder;
        private Visibility _preFullScreenTopBarVisibility;
        private bool _preFullScreenShieldReleased;
        private bool _preFsTopmost;
        private System.Windows.Shell.WindowChrome? _chrome;

        /// <summary>
        /// F11 全屏开关：本机低级键盘钩子。
        /// ★ 必须用 LL 钩子而不是 WPF KeyDown——键盘焦点常在 RDP 的子 HWND 里，
        ///   WPF 的键盘事件收不到。只有当前 RDP 画面持有前台键盘焦点时才处理 F11。
        /// </summary>
        private LowLevelKeyboardHook? _fsKeyHook;

        /// <summary>全屏时的退出热键（键盘版）。只在全屏生效，非全屏不吞键。</summary>
        private LowLevelKeyboardHook? _fsEscHook;

        /// <summary>全屏热键的**鼠标版**（侧键等）。WH_MOUSE_LL。</summary>
        private LowLevelMouseHook? _fsMouseToggleHook;
        /// <summary>退出全屏热键的鼠标版。</summary>
        private LowLevelMouseHook? _fsMouseExitHook;
        private volatile int _fullScreenHotkeyConfigVersion;
        private volatile RdpConsole? _hookTarget;

        /// <summary>全局设置里的全屏热键改了 → 所有画面重新装钩子。</summary>
        public static void NotifyFullScreenHotkeysChanged()
        {
            try { FullScreenHotkeysChanged?.Invoke(); } catch { }
        }
        private static event Action? FullScreenHotkeysChanged;

        /// <summary>设置里改了全屏热键 → 重新装钩子（必须在 UI 线程）。</summary>
        private void OnFullScreenHotkeysChanged()
        {
            void Update()
            {
                InstallFullScreenHooks();
                foreach (var row in _rows) row.Console?.SyncRelayHotkey("全屏热键更新");
            }
            try
            {
                if (Dispatcher.CheckAccess()) Update();
                else Dispatcher.BeginInvoke(new Action(Update));
            }
            catch { }
        }

        private RdpConsole? ReadHookTarget((int X, int Y)? mouse = null)
        {
            var target = _hookTarget;
            return !_changingFullScreenLayout && target?.CanReceiveHook(mouse) == true ? target : null;
        }

        private RdpConsole? GetRdpHotkeyTarget((int X, int Y)? mouse = null)
        {
            var console = _viewing?.Console;
            if (NativeHotkey.HotkeysSuppressed || !IsLoaded || !IsVisible || !ViewPage.IsVisible
                || _changingFullScreenLayout || console?.IsCurrentHotkeySurface != true) return null;

            bool belongsToSurface = mouse is { } point
                ? console.RdpSurfaceContainsPoint(point.X, point.Y)
                : console.RdpSurfaceHasFocus;
            return belongsToSurface && console.IsConnected ? console : null;
        }

        private bool CanOwnLocalRdpInput() =>
            IsLoaded && IsVisible && ViewPage.IsVisible &&
            _rdpStateOwner is { IsActive: true, WindowState: not WindowState.Minimized } &&
            _viewing?.Console is { IsConnected: true };

        private void ReleaseLocalRdpInput()
        {
            _hookTarget = null;
            StopRawSideInput();
            if (_rdpEscapeHook == null && _fsKeyHook == null && _fsEscHook == null &&
                _fsMouseToggleHook == null && _fsMouseExitHook == null) return;
            _fullScreenHotkeyConfigVersion++;
            CancelRdpEscape();
            _rdpEscapeHook?.Dispose();
            _rdpEscapeHook = null;
            ReleaseFullScreenBindings();
        }

        private void RefreshLocalRdpInput()
        {
            if (!CanOwnLocalRdpInput()) { ReleaseLocalRdpInput(); return; }
            if (_rdpEscapeHook?.IsHooked != true) InstallFullScreenHooks();
            else RefreshRawSideInput();
        }

        private void RearmFullScreenHooks()
        {
            if (!CanOwnLocalRdpInput()) { ReleaseLocalRdpInput(); return; }
            if (_rdpEscapeHook?.IsHooked != true) { InstallFullScreenHooks(); return; }
            RefreshRawSideInput();
            if (_fsKeyHook?.Rearm() == false || _fsEscHook?.Rearm() == false
                || _fsMouseToggleHook?.Rearm() == false || _fsMouseExitHook?.Rearm() == false)
            {
                InstallFullScreenHooks();
                return;
            }
            InstallRdpEscapeHook();
        }

        private RawMouseInput? _rawSideInput;
        private RdpConsole? _rawSideTarget;

        private void StopRawSideInput()
        {
            if (_rawSideTarget != null) _rawSideTarget.RawSideInputAttached = false;
            _rawSideTarget = null;
            _rawSideInput?.Dispose();
            _rawSideInput = null;
        }

        private void RefreshRawSideInput()
        {
            var target = _viewing?.Console;
            _hookTarget = target;
            var settings = App.Config.Settings;
            static bool IsSideBinding(string? value) => HotkeySpec.ParseRdpHotkey(value)?.MouseButton is "X1" or "X2";
            if (!settings.RdpRawSideButtons || !IsLoaded || !ViewPage.IsVisible || target == null ||
                !(target.IsLooking || IsSideBinding(settings.LockHotkey) || IsSideBinding(settings.FullScreenHotkey)
                    || IsSideBinding(settings.ExitFullScreenHotkey)) || Window.GetWindow(this) is not Window owner)
            {
                StopRawSideInput();
                return;
            }
            if (_rawSideInput?.IsActive == true && ReferenceEquals(target, _rawSideTarget)) return;
            StopRawSideInput();
            var input = RawMouseInput.TryCreate(owner);
            if (input == null) return;
            input.SidePressed = button =>
            {
                var cursor = System.Windows.Forms.Cursor.Position;
                if (!ReferenceEquals(target, GetRdpHotkeyTarget((cursor.X, cursor.Y)))) return false;
                var settings = App.Config.Settings;
                bool Matches(string? value)
                {
                    var spec = HotkeySpec.ParseRdpHotkey(value);
                    return spec?.MouseButton == button && spec.ModifiersMatch();
                }
                bool toggle = Matches(settings.FullScreenHotkey);
                bool exitOnly = !toggle && _isFullScreen && Matches(settings.ExitFullScreenHotkey);
                if (toggle || exitOnly)
                {
                    if (target.ClaimSidePress(button, true, RawMouseInput.MessageTime))
                        QueueFullScreenHotkey(target, mouse: true, exitOnly: exitOnly);
                    return true;
                }
                return target.HandleRawLookButton(button);
            };
            if (!input.Start()) { input.Dispose(); return; }
            _rawSideInput = input;
            _rawSideTarget = target;
            target.RawSideInputAttached = true;
        }

        /// <summary>
        /// 按当前配置（重新）安装全屏热键。
        ///
        /// ★★ 3.2.6：键盘键和鼠标键走**两套不同的钩子** ★★
        ///   用户实测反馈：「鼠标侧键5，无论是否启用自由视角，均不生效快捷键」。
        ///   根因：原来只装了 LowLevelKeyboardHook(WH_KEYBOARD_LL)，
        ///   而 HotkeySpec 支持鼠标键（X1/X2…），录进去后钩子永远收不到事件，
        ///   装是"成功"的（IsHooked=True），按键却完全无效 —— 静默失效最难查。
        ///
        ///   现在按 spec.IsMouse 分派：
        ///     · 键盘键 → LowLevelKeyboardHook（原有行为）
        ///     · 鼠标键 → LowLevelMouseHook(WH_MOUSE_LL) + HotkeySpec.MatchesMouse
        ///   WH_MOUSE_LL 能收到侧键（WM_XBUTTONDOWN），不会吞掉普通移动/点击，
        ///   只在命中热键时返回 true 吞掉该次事件。
        /// </summary>
        private void ReleaseFullScreenBindings()
        {
            try { _fsKeyHook?.Dispose(); _fsKeyHook = null; } catch { }
            try { _fsEscHook?.Dispose(); _fsEscHook = null; } catch { }
            try { _fsMouseToggleHook?.Dispose(); _fsMouseToggleHook = null; } catch { }
            try { _fsMouseExitHook?.Dispose(); _fsMouseExitHook = null; } catch { }
        }

        private void InstallFullScreenHooks()
        {
            if (!CanOwnLocalRdpInput()) { ReleaseLocalRdpInput(); return; }
            RefreshRawSideInput();
            _fullScreenHotkeyConfigVersion++;
            ReleaseFullScreenBindings();
            var toggleSpec = HotkeySpec.ParseRdpHotkey(App.Config.Settings.FullScreenHotkey, "F11");
            var exitSpec = HotkeySpec.ParseRdpHotkey(App.Config.Settings.ExitFullScreenHotkey);

            // 同一个键不重复装（否则一次按下会触发两次）
            bool exitIsSameAsToggle = exitSpec != null
                && string.Equals(exitSpec.ToString(), toggleSpec?.ToString(), StringComparison.OrdinalIgnoreCase);

            // ── ① 进入/退出全屏 ─────────────────────────────────────
            if (toggleSpec != null)
            {
                try
                {
                    InstallOneFullScreenHotkey(toggleSpec, exitOnly: false);
                }
                catch (Exception ex) { App.AppendErrorLog("ConsolePage.FullScreenHook", ex); }
            }

            // ── ② 退出全屏（可选）──────────────────────────────────
            if (exitSpec != null && !exitIsSameAsToggle)
            {
                try
                {
                    InstallOneFullScreenHotkey(exitSpec, exitOnly: true);
                }
                catch (Exception ex) { App.AppendErrorLog("ConsolePage.ExitFullScreenHook", ex); }
            }

            InstallRdpEscapeHook();
        }

        private void InstallOneFullScreenHotkey(HotkeySpec spec, bool exitOnly)
        {
            string role = exitOnly ? "exit" : "toggle";
            if (spec.IsMouse)
            {
                var hook = new LowLevelMouseHook { ObserveMovement = false };
                bool swallowUp = false;   // 按下被吞过 → 抬起也要吞，避免目标程序收到孤立抬起
                hook.Handler = ev =>
                {
                    try
                    {
                        if (ev.IsInjected) return false;          // 注入事件不触发，避免回环

                        // ★ 抬起必须与按下成对处理：
                        //   只吞 Down 会让目标程序/游戏收到一个孤立的 Up，
                        //   侧键绑定的动作可能因此"粘住"（实测这类 bug 很隐蔽）。
                        if (spec.MatchesMouseRelease(ev))
                        {
                            bool swallowThisUp = swallowUp;
                            swallowUp = false;
                            return swallowThisUp;
                        }

                        if (!spec.MatchesMouse(ev)) return false;   // 只看 Down
                        if (swallowUp) return true;
                        if (!spec.ModifiersMatch() || (exitOnly && !_isFullScreen)) return false;
                        var target = ReadHookTarget((ev.X, ev.Y));
                        if (target == null) return false;

                        if (!target.RawSideInputAttached || spec.MouseButton is not ("X1" or "X2")
                            || target.ClaimSidePress(spec.MouseButton, false, ev.Timestamp))
                            QueueFullScreenHotkey(target, mouse: true, exitOnly: exitOnly);
                        swallowUp = true;
                        return true;
                    }
                    catch { return false; }
                };
                if (hook.Install())
                {
                    if (exitOnly) _fsMouseExitHook = hook; else _fsMouseToggleHook = hook;
                    RdpConsole.Debug("全屏热键已安装：" + spec + "（鼠标，WH_MOUSE_LL）role=" + role);
                }
                else hook.Dispose();
                return;
            }

            RdpConsole? keyboardTarget = null;
            var kb = new LowLevelKeyboardHook
            {
                Spec = spec,
                CanTrigger = () =>
                {
                    keyboardTarget = exitOnly && !_isFullScreen ? null : ReadHookTarget();
                    return keyboardTarget != null;
                },
                Pressed = () =>
                {
                    if (keyboardTarget is { } target) QueueFullScreenHotkey(target, mouse: false, exitOnly: exitOnly);
                },
            };
            if (kb.Install())
            {
                if (exitOnly) _fsEscHook = kb; else _fsKeyHook = kb;
                RdpConsole.Debug("全屏热键已安装：" + spec + "（键盘，WH_KEYBOARD_LL）role=" + role);
            }
            else kb.Dispose();
        }

        private void QueueFullScreenHotkey(RdpConsole target, bool mouse, bool exitOnly)
        {
            int generation = target.ConnectionGeneration;
            int context = target.HotkeyContext;
            int configVersion = _fullScreenHotkeyConfigVersion;
            long posted = Environment.TickCount64;
            bool wasFullScreen = _isFullScreen;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (Environment.TickCount64 - posted > InputSnapshot<RdpConsole>.ExpiryMs ||
                    configVersion != _fullScreenHotkeyConfigVersion || context != target.HotkeyContext
                    || generation != target.ConnectionGeneration
                    || wasFullScreen != _isFullScreen) return;
                (int, int)? position = null;
                if (mouse)
                {
                    var cursor = System.Windows.Forms.Cursor.Position;
                    position = (cursor.X, cursor.Y);
                }
                if (!ReferenceEquals(target, GetRdpHotkeyTarget(position))) return;
                if (exitOnly) ExitFullScreen("ExitHotkey");
                else ToggleFullScreen();
            }));
        }

        private void BtnFullScreen_Click(object sender, RoutedEventArgs e)
        {
            if (_isFullScreen) ExitFullScreen();
            else EnterFullScreen();
        }

        /// <summary>F11 全屏开关。本机 LL 钩子在子 HWND 持有焦点时也能收到键。</summary>
        private void ToggleFullScreen()
        {
            if (_isFullScreen) ExitFullScreen();
            else EnterFullScreen();
        }

        /// <summary>若处于全屏则立即退出（供切页 / 关闭等外部场景调用）。</summary>
        public void ExitFullScreenIfActive()
        {
            if (_isFullScreen) ExitFullScreen();
        }

        // 全屏用的最小 Win32 通道。
        // ★ WPF 的 Left/Top/Width/Height 是 DIP 且被 WindowChrome 的隐形
        //   WS_THICKFRAME 外扩一圈（4K/150% 下 +26px），永远差一点盖不满。
        //   进入全屏后用 SetWindowPos 直接下物理像素矩形，一次到位。
        private static class FsNative
        {
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            public struct WindowPlacement
            {
                public int Length, Flags, ShowCommand;
                public int MinX, MinY, MaxX, MaxY;
                public int NormalLeft, NormalTop, NormalRight, NormalBottom;
            }

            [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
            public static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);

            [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
            public static extern bool SetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            public static extern IntPtr GetForegroundWindow();

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            public static extern bool IsChild(IntPtr parent, IntPtr child);

            [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
            public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
                int x, int y, int cx, int cy, uint flags);
            public const uint SWP_NOZORDER = 0x0004;
            public const uint SWP_NOACTIVATE = 0x0010;
        }

        private void EnterFullScreen()
        {
            var win = Window.GetWindow(this);
            bool nativePicture=CurrentNativePresentationView()?.ReadPictureStatus().Ready==true;
            var console = nativePicture ? null : _viewing?.Console;
            if (_isFullScreen || _changingFullScreenLayout || win == null || console == null && !nativePicture) return;

            RdpConsole[]? consoles = null;
            bool entered = false;
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(win).EnsureHandle();
                _preFullScreenPlacement = new FsNative.WindowPlacement
                {
                    Length = System.Runtime.InteropServices.Marshal.SizeOf<FsNative.WindowPlacement>()
                };
                if (!FsNative.GetWindowPlacement(hwnd, ref _preFullScreenPlacement))
                    throw new System.ComponentModel.Win32Exception();

                var screen = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
                _preFullScreenStyle = win.WindowStyle;
                _preFullScreenResize = win.ResizeMode;
                _preFsTopmost = win.Topmost;
                _preFullScreenTopBarVisibility = TopBar?.Visibility ?? Visibility.Visible;
                _preFullScreenShieldReleased = _shieldReleased;
                if (win.Content is FrameworkElement root) _preFullScreenMargin = root.Margin;
                _chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(win);
                if (_chrome != null) _preFullScreenResizeBorder = _chrome.ResizeBorderThickness;

                consoles = BeginFullScreenLayoutChange();
                _isFullScreen = true;
                RefreshViewportAspect();
                RdpConsole.Debug("进入全屏 · 钩子 hooked=" + (_fsKeyHook?.IsHooked == true)
                    + " canTrigger=" + (GetRdpHotkeyTarget() != null));

                // 全屏不保护：直接解锁。
                ApplyShieldToAllTiles(false);
                SetShieldReleased(true);

                win.WindowStyle = WindowStyle.None;
                win.ResizeMode = ResizeMode.NoResize;
                if (win.Content is FrameworkElement r) r.Margin = new Thickness(0);
                if (_chrome != null) _chrome.ResizeBorderThickness = new Thickness(0);
                (MainWindowRef ?? win as MainWindow)?.SetChromeFullscreen(true);
                SetFullScreenMenuVisibleImmediate(false);
                if (TopBar != null) TopBar.Visibility = Visibility.Collapsed;

                // The monitor bounds and SetWindowPos both use device pixels.
                win.WindowState = WindowState.Normal;
                if (!FsNative.SetWindowPos(hwnd, IntPtr.Zero, screen.Left, screen.Top, screen.Width, screen.Height,
                    FsNative.SWP_NOZORDER | FsNative.SWP_NOACTIVATE))
                    throw new System.ComponentModel.Win32Exception();
                win.Topmost = true;
                SoulLink.Services.WindowCorners.RemoveRounded(hwnd);
                EnsureFullScreenMenuWatch(true);
                if (win.IsActive && console is {RdpSurfaceHasFocus:false}) console.ForceKeyboardFocus();
                entered = true;
                Debug("进入全屏 " + screen.Width + "x" + screen.Height);
            }
            catch (Exception ex) { App.AppendErrorLog("EnterFullScreen", ex); }
            finally
            {
                if (consoles != null) CompleteFullScreenLayoutChange(consoles, entered);
                if (!entered && _isFullScreen) ExitFullScreen();
            }
        }

        private void BtnExitFullScreen_Click(object sender, RoutedEventArgs e) => ExitFullScreen();

        private void ExitFullScreen(
            [System.Runtime.CompilerServices.CallerMemberName] string from = "")
        {
            var win = Window.GetWindow(this);
            if (!_isFullScreen || _changingFullScreenLayout || win == null) return;

            RdpConsole[]? consoles = null;
            try
            {
                RdpConsole.Debug("退出全屏 · from=" + from + " 当前_isFullScreen=" + _isFullScreen);
                consoles = BeginFullScreenLayoutChange();
                _isFullScreen = false;
                RefreshViewportAspect();
                SetShieldReleased(_preFullScreenShieldReleased && _shieldReleased);
                UpdateShield();

                EnsureFullScreenMenuWatch(false);
                if(ReferenceEquals(NativeViewModeMenu.PlacementTarget,BtnFullScreenNativeViewMode))NativeViewModeMenu.IsOpen=false;
                if(_nativeScaleMenu?.PlacementTarget==BtnFullScreenNativeScale)_nativeScaleMenu.IsOpen=false;
                SetFullScreenMenuVisibleImmediate(false);

                if (_chrome != null) _chrome.ResizeBorderThickness = _preFullScreenResizeBorder;
                win.ResizeMode = _preFullScreenResize;
                win.WindowStyle = _preFullScreenStyle;
                win.Topmost = _preFsTopmost;
                if (win.Content is FrameworkElement root) root.Margin = _preFullScreenMargin;
                if (TopBar != null) TopBar.Visibility = _preFullScreenTopBarVisibility;
                (MainWindowRef ?? win as MainWindow)?.SetChromeFullscreen(false);

                var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                // Restore the show state and normal bounds together. Maximized windows
                // still need the pre-fullscreen bounds for their next unmaximize.
                if (!FsNative.SetWindowPlacement(hwnd, ref _preFullScreenPlacement))
                    throw new System.ComponentModel.Win32Exception();
                SoulLink.Services.WindowCorners.ApplyRounded(hwnd);
                Debug("退出全屏");
            }
            catch (Exception ex) { App.AppendErrorLog("ExitFullScreen", ex); }
            finally
            {
                if (consoles != null) CompleteFullScreenLayoutChange(consoles, fullScreen: false);
            }
        }

        private void EnsureFullScreenMenuWatch(bool on)
        {
            try
            {
                if (!on)
                {
                    _fullScreenMenuWatch?.Stop();
                    return;
                }
                if (_fullScreenMenuWatch == null)
                {
                    _fullScreenMenuWatch = new System.Windows.Threading.DispatcherTimer
                    { Interval = TimeSpan.FromMilliseconds(60) };
                    _fullScreenMenuWatch.Tick += OnFullScreenMenuTick;
                }
                _fullScreenMenuWatch.Start();
            }
            catch (Exception ex) { App.AppendErrorLog("EnsureFullScreenMenuWatch", ex); }
        }

        private void OnFullScreenMenuTick(object? sender, EventArgs e)
        {
            try
            {
                if (!_isFullScreen) { EnsureFullScreenMenuWatch(false); return; }
                var win = Window.GetWindow(this);
                if (win == null || !win.IsVisible) return;
                // Ignore pointer activity in other applications. The foreground RDP child
                // still belongs to this window even if WPF does not report keyboard focus.
                var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                var foreground = FsNative.GetForegroundWindow();
                if (foreground == IntPtr.Zero || (foreground != hwnd && !FsNative.IsChild(hwnd, foreground))) return;

                var cursor = System.Windows.Forms.Cursor.Position;
                var position = PointFromScreen(new Point(cursor.X, cursor.Y));
                bool insideWidth = position.X >= 0 && position.X < ActualWidth;
                double y = position.Y;
                bool inHotZone = insideWidth && y >= 0 && y <= FullScreenHotZone;
                if (inHotZone)
                {
                    SetFullScreenMenuVisible(true);
                    _fullScreenMenuHideAt = DateTime.UtcNow.AddSeconds(0.3);
                    return;
                }

                // 鼠标在菜单上、正在使用下拉菜单，或用键盘操作时保持显示。
                if (_fullScreenMenuVisible &&
                    ((insideWidth && y >= 0 && y <= FullScreenMenuBar.ActualHeight) || FullScreenSwitchMenu.IsOpen || NativeViewModeMenu.IsOpen || _nativeScaleMenu?.IsOpen==true ||
                     (FullScreenMenuBar.IsKeyboardFocusWithin && KeyboardFocusPresentation.Current.FromKeyboard)))
                {
                    _fullScreenMenuHideAt = DateTime.UtcNow.AddSeconds(0.3);
                    return;
                }

                if (_fullScreenMenuVisible && DateTime.UtcNow >= _fullScreenMenuHideAt)
                    SetFullScreenMenuVisible(false);
            }
            catch { }
        }

        /// <summary>
        /// 只切换菜单条可见性，由布局测量占位高度。
        /// 用于进入全屏时先让布局落定，再与其它元素一起刷新。
        /// </summary>
        private void SetFullScreenMenuVisibleImmediate(bool visible)
        {
            try
            {
                _fullScreenMenuVisible = visible;
                if (FullScreenMenuBar != null)
                    FullScreenMenuBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
            catch { }
        }

        /// <summary>显示/收起菜单条：改行高，RDP 会跟着缩放（不是浮层遮挡）。</summary>
        private void SetFullScreenMenuVisible(bool visible)
        {
            try
            {
                if (_fullScreenMenuVisible == visible) return;
                // ViewportHost.SizeChanged arranges tiles for the new row height.
                SetFullScreenMenuVisibleImmediate(visible);
            }
            catch (Exception ex) { App.AppendErrorLog("SetFullScreenMenuVisible", ex); }
        }

        private void BtnFullScreenSwitch_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                RebuildFullScreenSwitchMenu();
                if (FullScreenSwitchMenu == null) return;
                FullScreenSwitchMenu.PlacementTarget = BtnFullScreenSwitch;
                FullScreenSwitchMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                FullScreenSwitchMenu.IsOpen = true;
            }
            catch (Exception ex) { App.AppendErrorLog("BtnFullScreenSwitch_Click", ex); }
        }

        private void RebuildFullScreenSwitchMenu()
        {
            try
            {
                if (FullScreenSwitchMenu == null) return;
                FullScreenSwitchMenu.Items.Clear();

                foreach (var t in _tiles)
                {
                    if (t.Console?.IsConnected != true) continue;
                    var mi = new MenuItem
                    {
                        Header = t.Row.Account.Caption,
                        IsCheckable = true,
                        IsChecked = ReferenceEquals(t, _focusTile),
                    };
                    var tile = t;
                    mi.Click += (_, __) =>
                    {
                        SetFocus(tile.Row, reason: "fullscreen-switch");
                        ApplyLayout();
                        FullScreenTitle.Text = tile.Row.Account.Caption;
                    };
                    FullScreenSwitchMenu.Items.Add(mi);
                }

                if (FullScreenSwitchMenu.Items.Count > 0)
                    FullScreenSwitchMenu.Items.Add(new Separator());
                var exitItem = new MenuItem { Header = "退出全屏" };
                exitItem.Click += (_, __) => ExitFullScreen();
                FullScreenSwitchMenu.Items.Add(exitItem);

                FullScreenTitle.Text = _viewing?.Account.Caption ?? "全屏";
            }
            catch (Exception ex) { App.AppendErrorLog("RebuildFullScreenSwitchMenu", ex); }
        }
    }
}
