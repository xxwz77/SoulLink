using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;
using System.Threading;

namespace SoulLink.Controls
{
    /// <summary>
    /// 一个内嵌的 RDP 控制台画面。
    ///
    /// 关键技术点（都是实测出来的，别改）：
    /// 1. 本机没有 aximp，用 <see cref="RdpAxHost"/> 手写 AxHost，CLSID 用 v9；
    /// 2. 密码必须走原生 IDispatch 按 DISPID=1 写入（见 <see cref="NativeDispatch"/>）；
    /// 3. 连接前先把目标会话 tsdiscon，否则 RDP 会新建一个空会话（HANDOFF 10.3）；
    /// 4. 初始化顺序：ServerInfo → Static → Redirect → Display → Performance → 密码 → Connect。
    /// </summary>
    public sealed partial class RdpConsole : Grid, IDisposable
    {
        /// <summary>Microsoft RDP Client Control - version 9</summary>
        public const string ClsidV9 = "{A3BC03A0-041D-42E3-AD22-882B7865C9C5}";
        /// <summary>version 10（v9 不可用时的备选）</summary>
        public const string ClsidV10 = "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}";
        /// <summary>version 11（再备选）</summary>
        public const string ClsidV11 = "{A0C63C30-F08D-4AB4-907C-34905D770C7D}";

        // ★ 2.17.51（.NET 11 迁移）：原来每次访问都 new 一个数组，每重连一遍就多分配一次。
        //   候选表是常量，缓存成静态只读即可（3 个 CLSID 全程不变）。
        private static readonly string[] CandidateClsids = { ClsidV9, ClsidV10, ClsidV11 };

        private readonly RdpViewportHost _host = new();

        internal void UpdateViewportClip(FrameworkElement viewport)
        {
            _host.Viewport = viewport;
            _host.UpdateViewportClip();
        }
        private RdpAxHost? _ax;
        private dynamic? _ocx;
        private bool _lanConnection;
        private bool _localSessionConnection;
        private ModuleMessaging.RdpTarget? _connectedTarget;
        private bool _disposed;

        public Account? Account { get; private set; }

        /// <summary>
        /// 绑定账号但不连接 RDP。
        ///
        /// ★ 必须单独提供：Account 原来只在 ConnectAsync 里赋值，
        ///   而"按会话号投送通道"的场景下这个 Console 可能从未连接过 RDP，
        ///   于是 Account 为 null → 投送被静默跳过（用户实测：监控说"开始投送"
        ///   却始终没有代理进程）。
        /// </summary>
        private Account? _boundAccount;

        public void BindAccount(Account account)
        {
            if (account == null) return;
            _boundAccount = account;
            if (Account == null || Account.Id == account.Id) Account = account;
        }

        /// <summary>当前会话的输入控制器（注入代理 + 坐标换算）。没连上时为 null。</summary>
        public SessionInput? Input { get; private set; }
        /// <summary>当前会话号（注入要用）</summary>
        public int CurrentSessionId { get; private set; }

        /// <summary>转视角是否启用（按住右键拖动）</summary>
        public bool LookModeEnabled { get; set; } = true;
        /// <summary>注入是否启用（关掉就只用 RDP 原生键鼠）</summary>
        public bool InjectEnabled { get; set; } = true;
        /// <summary>开启后，非锁定状态只在用户点击画面后允许远端键鼠，移出立即释放。</summary>
        public bool CaptureOnClick { get; set; }
        public bool PointerCaptureEnabled { get; private set; } = true;
        private bool _pointerCaptured;

        // ★ 释放态光标出界检测：画布矩形缓存（替代原来的 60ms 轮询定时器）。
        //   见 WatchPointerCaptureEventDriven() 的说明。
        private (int left, int top, int width, int height)? _canvasRectCache;
        private DateTime _canvasRectCacheAt = DateTime.MinValue;
        private static readonly TimeSpan CanvasRectTtl = TimeSpan.FromMilliseconds(120);

        /// <summary>注入活动文字，给界面显示</summary>
        public event Action<RdpConsole, string>? InputActivity;

        /// <summary>连接状态变化：true=画面已连上</summary>
        public event Action<RdpConsole, bool>? ConnectionChanged;
        /// <summary>一条人类可读的状态文字</summary>
        public event Action<RdpConsole, string>? StatusChanged;

        /// <summary>光标移出画面：请外层重新挂上保护层。</summary>
        public event Action<RdpConsole>? ShieldRearmRequested;

        /// <summary>
        /// 画布（多用户画面区）的屏幕矩形（物理像素）。由 ConsolePage 注入。
        ///
        /// ★ 重新上锁的判据必须是**画布范围**，不是单个 RDP 画面的矩形。
        ///   多画面时 RDP 只占画布的一格，光标在格子之间移动时会一直"移出 RDP"，
        ///   于是每跨一格就误判成一次"离开画面"而反复上锁。
        ///   以画布为界：只要还在画布内，就持续保持解锁状态。
        /// </summary>
        public Func<(int left, int top, int width, int height)?>? CanvasScreenRectProvider { get; set; }

        /// <summary>
        /// 画面格子（RdpConsole 的父容器）的屏幕矩形。
        /// 这是纯 WPF 元素，宿主窗口被移到屏幕外也不影响它 —— 用它做恢复坐标的唯一来源。
        /// </summary>
        public Func<(int left, int top, int width, int height)?>? HostScreenRectProvider { get; set; }

        /// <summary>请求外层显示/隐藏保护层（进入自由视角时隐藏，退出时恢复）。</summary>
        public event Action<RdpConsole, bool>? ShieldVisibleRequested;

        /// <summary>保护层被点掉：把键鼠真正交给 RDP。</summary>
        public void OnShieldReleased()
        {
            try
            {
                _pointerCaptured = true;
                PointerCaptureEnabled = true;
                GiveKeyboardFocus();
                Debug("保护层已解除（用户点击）");
            }
            catch { }
        }

        // ══════════════════════════════════════════════════════════════════
        // 保护层：禁用 RDP 原生窗口（2026-11-19 第三版实现）
        //
        // ★ 演进过程（三次都踩过，别再走回头路）：
        //   ① 半透明浮层压在画面上 → 分层窗口(WS_EX_LAYERED)压到
        //      mstscax 的 DirectComposition 表面上 → 整块黑屏。已废弃。
        //   ② 低级鼠标钩子只吞左键 Down/Up → 鼠标**移动**照样进 RDP，
        //      远程光标跟着动、悬停/拖动全生效，等于没保护。已废弃。
        //   ③ 当前：EnableWindow(宿主窗口, FALSE)。
        //      禁用只影响输入路由（WS_DISABLED + WM_ENABLE），
        //      **不新建/不销毁窗口、不动合成表面**，所以既不会黑屏，
        //      也不具备 0x119（VIDEO_SCHEDULER_INTERNAL_ERROR）的触发条件
        //      ——那次事故的成因是多窗口挂载/ActiveX 反复进出容器。
        //
        //   ★ 已知限制：禁用期间键盘完全进不去（这是"未接管"的应有语义）；
        //     恢复时要显式把焦点交回 RDP，否则用户会觉得"点了没反应"。
        // ══════════════════════════════════════════════════════════════════

        /// <summary>是否生效（勾选「点击画面才捕获键鼠」才有保护层）。</summary>
        public bool ShieldActive => CaptureOnClick;

        /// <summary>当前是否处于锁定态（键鼠尚未交给 RDP）。</summary>
        public bool ShieldLocked { get; private set; }

        /// <summary>锁定态变化：true=已锁，false=已交给 RDP。</summary>
        public event Action<RdpConsole, bool>? ShieldLockChanged;

        /// <summary>用户点击锁定中的画面 = 请求接管。</summary>
        public event Action<RdpConsole>? ShieldClicked;

        /// <summary>锁定时鼠标是否真的被拦住（宿主窗口确实处于禁用态）。</summary>
        public bool ShieldEnforced => !ShieldLocked || _hostDisabled;

        /// <summary>原生宿主窗口当前是否被我们禁用。</summary>
        private volatile bool _hostDisabled;
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool IsWindowEnabled(IntPtr hWnd);


        /// <summary>
        /// 锁定：禁用承载 ActiveX 的原生窗口。
        /// 幂等 —— 看门狗 150ms 就会调一次。
        /// </summary>
        public void LockShield(string reason)
        {
            if (_disposed) return;
            bool changed = !ShieldLocked;
            ShieldLocked = true;
            _pointerCaptured = false;
            PointerCaptureEnabled = false;
            if (changed)
            {
                Interlocked.Increment(ref _hotkeyContext);
                try { System.Windows.Input.Keyboard.ClearFocus(); } catch { }
                Debug("保护层锁定（" + reason + "）→ 禁用 RDP 原生窗口");
            }
            ApplyHostEnabled(false);
            if (changed) { try { ShieldLockChanged?.Invoke(this, true); } catch { } }
        }

        /// <summary>解锁：恢复原生窗口，把键鼠交给 RDP。</summary>
        public void UnlockShield(string reason) => UnlockShield(reason, restoreFocus: true);

        internal void UnlockShield(string reason, bool restoreFocus)
        {
            bool was = ShieldLocked || _hostDisabled;
            ShieldLocked = false;
            _pointerCaptured = true;
            PointerCaptureEnabled = true;
            ApplyHostEnabled(true);
            if (was)
            {
                Interlocked.Increment(ref _hotkeyContext);
                Debug("保护层解锁（" + reason + "）→ 恢复 RDP 原生窗口");
                try { ShieldLockChanged?.Invoke(this, false); } catch { }
            }
            // ★ 恢复后必须显式把键盘焦点交回 RDP：
            //   禁用期间 SetFocus 全部失败，不补这一步用户会觉得"点了没反应"。
            if (restoreFocus) GiveKeyboardFocus();
            if (was) PublishHookState();
        }

        /// <summary>
        /// 禁用/恢复承载 ActiveX 的原生窗口。
        ///
        /// ★ 用 _host.Handle（WindowsFormsHost 的原生 HWND），不是 _ax.Handle：
        ///   禁用宿主的整个子树（含 ActiveX 与 IHWindowClass）一并生效。
        /// </summary>
        private void ApplyHostEnabled(bool enabled)
        {
            try
            {
                IntPtr handle = IntPtr.Zero;
                try { handle = _host?.Handle ?? IntPtr.Zero; } catch { handle = IntPtr.Zero; }
                if (handle == IntPtr.Zero)
                {
                    // 句柄还没建好：先记状态，看门狗下一轮再来。
                    _hostDisabled = false;
                    return;
                }

                // 已经是目标状态就别重复调：每调一次都会发一条 WM_ENABLE。
                bool want = enabled && !FreeRdpDisplayStalled;
                bool now = IsWindowEnabled(handle);
                if (now == want)
                {
                    _hostDisabled = !want;
                    return;
                }

                EnableWindow(handle, want);
                _hostDisabled = !IsWindowEnabled(handle);
                if (want && !_hostDisabled && IsVisible) _freeRdp?.NotifyViewportShown();
                Debug("保护层：" + (want ? "恢复" : "禁用") + " RDP 宿主窗口 hwnd=" + handle
                      + " nowEnabled=" + !_hostDisabled);
            }
            catch (Exception ex)
            {
                _hostDisabled = false;
                App.AppendErrorLog("保护层.ApplyHostEnabled", ex);
            }
        }

        /// <summary>
        /// 自愈：确保"该禁用时确实禁用"。
        /// 由 ConsolePage 的 150ms 看门狗周期调用，不依赖某一次回调。
        /// </summary>
        public void EnsureShieldEnforced()
        {
            if (_disposed) return;
            if (ShieldLocked) ApplyHostEnabled(false);
            else if (_hostDisabled) ApplyHostEnabled(true);
        }

        // ── 焦点归属识别 ────────────────────────────────────────────────────
        //
        // 解锁后 RDP 原生窗口恢复启用，鼠标点击被它自己吞掉，
        // WPF 的格子 Border 根本收不到 MouseLeftButtonUp。
        // 所以"点画面切焦点"不能靠 WPF 点击事件，只能**问系统**：
        // 当前键盘焦点到底落在哪个 RDP 窗口里。

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public int rcCaretLeft, rcCaretTop, rcCaretRight, rcCaretBottom;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetGUIThreadInfo(int threadId, ref GUITHREADINFO info);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct ScreenPoint
        {
            public int X;
            public int Y;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(ScreenPoint point);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out ScreenPoint point);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "ReleaseCapture")]
        private static extern bool ReleaseNativeMouseCapture();

        private sealed record HotkeyWindows(IntPtr Owner, IntPtr Surface)
        {
            // Query the foreground input queue, never the saved focus of an inactive thread.
            public string? WindowsInputLoss()
            {
                if (!IsForeground()) return "前台已切换";
                var gui = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
                if (!GetGUIThreadInfo(0, ref gui)) return "无法确认前台输入";
                if (!Contains(gui.hwndFocus)) return "键盘焦点已离开远程画面";
                if (gui.hwndCapture != IntPtr.Zero && !Contains(gui.hwndCapture))
                    return "鼠标捕获已转移";
                return null;
            }

            public void ReleaseLocalMouse()
            {
                // GetCapture only returns a window on the calling thread. Do not
                // touch another process, a different tile or an unrelated WPF drag.
                if (Surface != IntPtr.Zero && Contains(GetCapture())) ReleaseNativeMouseCapture();
            }

            public bool HasFocus(bool requireKeyboardFocus = false)
            {
                if (!IsForeground()) return false;
                var gui = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
                if (!GetGUIThreadInfo(0, ref gui)) return false;
                return Contains(requireKeyboardFocus || gui.hwndFocus != IntPtr.Zero ? gui.hwndFocus : gui.hwndActive);
            }

            public bool HitTest(int x, int y)
                => IsForeground() && Contains(WindowFromPoint(new ScreenPoint { X = x, Y = y }));

            public bool IsForeground()
            {
                if (Owner == IntPtr.Zero || Surface == IntPtr.Zero || !IsWindowEnabled(Surface)) return false;
                IntPtr foreground = GetForegroundWindow();
                return foreground == Owner || Contains(foreground);
            }

            private bool Contains(IntPtr window)
                => window != IntPtr.Zero && (window == Surface || IsChild(Surface, window));
        }

        /// <summary>
        /// 本画面（的 ActiveX 子树）当前是否持有键盘焦点。
        ///
        /// ★ 判定要同时看三处，缺一不可（都实测过）：
        ///   · hwndFocus —— 光标真正落入的那个子窗口（通常是 IHWindowClass）；
        ///   · hwndActive —— 前台线程的活动窗口（点子窗口时可能只有它变）；
        ///   · 前台窗口本身 —— 用户刚点进来时焦点还没完全沉降。
        ///
        /// 只看 AxHost.ContainsFocus 不够：RDP 的焦点常落在它自己创建的子窗口上。
        /// </summary>
        public bool HasKeyboardFocus
        {
            get
            {
                try
                {
                    if (_disposed) return false;
                    if (UsesFreeRdp) return FreeRdpHasKeyboardFocus();
                    if (_ax == null || !_ax.IsHandleCreated) return false;
                    IntPtr root = _host?.Handle ?? IntPtr.Zero;
                    if (root == IntPtr.Zero) return false;

                    // ★ 被我们禁用的宿主窗口不算"持有焦点"。
                    //   禁用只是让消息进不来，键盘焦点**仍然停在原来的子窗口上**
                    //   （Windows 不会因为 EnableWindow(FALSE) 就转移焦点）。
                    //   不排除它的话，锁定态点 B 之后看门狗会把焦点拉回 A
                    //   —— 用户实测："从 A 到 B，焦点窗会自动回 A"。
                    if (_hostDisabled) return false;
                    if (!IsWindowEnabled(root)) return false;

                    // ① AxHost 自己的判断（最快，但不一定准）
                    if (_ax.ContainsFocus) return true;

                    // ② 前台窗口是否属于本画面
                    IntPtr fg = GetForegroundWindow();
                    if (fg != IntPtr.Zero && (fg == root || IsChild(root, fg))) return true;

                    // ③ 本进程 UI 线程的焦点窗口是否属于本画面（最可靠）
                    try
                    {
                        var gi = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
                        int tid = (int)GetWindowThreadProcessId(root, IntPtr.Zero);
                        if (tid != 0 && GetGUIThreadInfo(tid, ref gi))
                        {
                            if (gi.hwndFocus != IntPtr.Zero
                                && (gi.hwndFocus == root || IsChild(root, gi.hwndFocus))) return true;
                            if (gi.hwndActive != IntPtr.Zero
                                && (gi.hwndActive == root || IsChild(root, gi.hwndActive))) return true;
                        }
                    }
                    catch { }

                    return false;
                }
                catch { return false; }
            }
        }

        /// <summary>
        /// RDP 控件收到 WM_MOUSEACTIVATE：用户点了这个画面。
        /// 立即广播给外层，让它当拍把焦点切过来（不等看门狗轮询）。
        /// </summary>
        private void OnAxMouseActivated(RdpAxHost ax)
        {
            try
            {
                // 只广播，不做 UI 操作 —— 这里还在 RDP 的窗口过程里。
                ShieldClicked?.Invoke(this);
            }
            catch { }
        }

        /// <summary>
        /// 把**真实键盘焦点**转移给本画面的 RDP 控件。
        ///
        /// ★ 与 GiveKeyboardFocus 的区别：后者在保护层锁定时会主动放弃
        ///   （CaptureOnClick &amp;&amp; !_pointerCaptured 时直接 return）。
        ///   而这里用于"用户刚刚点了这一格"的场景，必须无条件生效 ——
        ///   否则 A 的原生窗口会一直持有系统焦点，看门狗又把焦点拉回 A
        ///   （用户实测："焦点框回落到 A"）。
        /// ★ 必须在宿主窗口**已恢复启用**之后调用，否则 SetFocus 会失败。
        /// </summary>
        public void ForceKeyboardFocus()
        {
            try
            {
                if (_freeRdp is { } client)
                {
                    if (FreeRdpCanReceiveFocus && IsCurrentHotkeySurface) client.RequestInputFocus();
                    return;
                }
                if (_disposed || _ax == null || !_ax.IsHandleCreated) return;
                if (_hostDisabled) return;   // 还锁着就不抢焦点
                UpdateHotkeyWindows();
                if (!OwnsForegroundWindow) return;

                _host.Focusable = false;
                var form = System.Windows.Forms.Control.FromChildHandle(_ax.Handle);
                IntPtr target = form?.Handle ?? _ax.Handle;

                _ax.Focus();
                SetFocus(target);
            }
            catch { }
        }

        /// <summary>用户在锁定中的画面上点了鼠标 = 请求接管。</summary>
        public void RequestTakeover()
        {
            if (_disposed) return;
            UnlockShield("用户点击画面");
            try { ShieldClicked?.Invoke(this); } catch { }
        }
        /// <summary>连接代次：每次主动重连递增，后台恢复时可据此重新锁定。</summary>
        public int ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

        /// <summary>实际承载 ActiveX 的原生窗口；重连后句柄可能变化。</summary>
        public IntPtr NativeViewportHandle
        {
            get
            {
                try { return _freeRdpPanel?.IsHandleCreated == true ? _freeRdpPanel.Handle : _ax?.IsHandleCreated == true ? _ax.Handle : IntPtr.Zero; }
                catch { return IntPtr.Zero; }
            }
        }

        public bool IsConnected => UsesFreeRdp ? FreeRdpEffectiveState > 0
            : HasNativeConnection && _lanConnection == AccountScope.IsLanAgentPaired(Account)
            && _localSessionConnection == UsesLocalSession(Account);

        internal static bool UsesLocalSession(Account? account) => AccountScope.UsesLocalDelivery(account);

        internal static bool CanDeliverLocalAgent(Account? account) => account != null &&
            UsesLocalSession(account) && !AccountScope.IsPrimaryUser(account);

        private bool HasNativeConnection => ReadNativeConnectionState() == 1;
        private bool _nativeDisconnectRequested;
        private TaskCompletionSource? _connectionAttempt;
        internal bool IsRdpConnecting => _connectionAttempt != null || _localReconnect != null;
        private bool _connectingFreeRdp;

        private int? ReadNativeConnectionState()
        {
            try { return _ocx == null ? 0 : (int)_ocx.Connected; }
            catch { return null; }
        }

        private async Task<bool> WaitForNativeDisconnectAsync(Func<bool>? authorize,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        {
            if (!_nativeDisconnectRequested) return true;

            var elapsed = Stopwatch.StartNew();
            while (!_disposed && !cancellationToken.IsCancellationRequested && RdpSessionOperation.IsAuthorized(authorize))
            {
                if (ReadNativeConnectionState() == 0)
                {
                    _nativeDisconnectRequested = false;
                    Debug("旧 Windows RDP 控件已确认断开");
                    return true;
                }
                if (elapsed.Elapsed >= (timeout ?? TimeSpan.FromSeconds(5))) break;
                await Task.Delay(50, cancellationToken);
            }
            return false;
        }

        internal async Task<bool> TrySendRemoteEscapeAsync()
        {
            if (!InputAllowed || ShieldLocked || _hostDisabled || !IsConnected) return false;
            try
            {
                if (!UsesFreeRdp)
                    return _ocx is object ocx && NativeDispatch.TrySendRdpEscape(ocx);

                // FreeRDP has no ActiveX control. Use the already bound local session input.
                if (!IsRelativeInputReady || Input is not { } input || (_captured && !ReferenceEquals(input, _captureInput)))
                    return false;
                int generation = ConnectionGeneration, context = HotkeyContext, capture = FreeLookCaptureId;
                bool looking = _captured;
                var reply = await input.Relay.SendAsync(new { Cmd = "key", Button = "Escape" }, 1000,
                    CancellationToken.None, authorize: () =>
                        ReferenceEquals(Input, input) && generation == ConnectionGeneration &&
                        capture == FreeLookCaptureId && IsCurrentHotkeySurface &&
                        (looking ? Volatile.Read(ref _captured) : context == HotkeyContext) &&
                        Volatile.Read(ref _hotkeyWindows)?.IsForeground() == true);
                return reply?.Ok == true;
            }
            catch (Exception ex)
            {
                Debug("发送远端 Esc 失败：" + ex.Message);
                return false;
            }
        }

        public RdpConsole()
        {
            Background = System.Windows.Media.Brushes.Black;

            // ★ 让 WPF 别争夺键盘：所有按键都应当直达 ActiveX 控件
            Focusable = false;
            System.Windows.Input.KeyboardNavigation.SetIsTabStop(_host, false);
            _host.Focusable = false;

            // ★★ 2.17.17：WindowsFormsHost 不再在构造时就挂进视觉树。★★
            //
            //   WindowsFormsHost 是**独立 HWND**，不参与 WPF/DWM 的圆角裁剪。
            //   一旦它进入视觉树，即使还没连接任何账号（Child 为空），
            //   也会在窗口上铺出一块方形不透明区域，把 DWM 的圆角盖成直角，
            //   并在窗口内侧露出一条与圆角错位的边。
            //
            //   实测（2026-11-20，本机）：
            //     · 高画质启动：AuroraBackdrop 每帧全量重绘，把这块方形区域刷成
            //       与周围一致的像素，视觉上被掩盖 → 看不到异常；
            //     · 中/低画质启动：背景不再重绘，方形块边界暴露 → 一圈灰/白边、
            //       圆角变直角、底边与右边还因为布局尚未完成而"缺口"；
            //     · 关掉 RDP 自启（不创建 Console）→ 完全正常；
            //     · 切后台再回来 → 触发一次重排重绘，整圈又被画出来。
            //   四个现象与"独立 HWND 盖住圆角"完全吻合。
            //
            //   现在改为：只在真正需要时（EnsureHost 成功创建 OCX 后）才挂上。
            //   未连接的账号不再影响窗口外观。
            _host.Visibility = Visibility.Collapsed;
            HookInput();
        }

        // ── 鼠标 → 远端注入 ──────────────────────────────────────────────────

        // ── 输入状态 ─────────────────────────────────────────────────────────

        /// <summary>画面是否处于「自由视角」捕获状态。</summary>
        private bool _captured;
        /// <summary>锁定期间补焦点的重试次数（避免无限制调用 Focus）。</summary>
        private int _keyboardFocusRetry = 20;
        private RawMouseInput? _rawInput;
        private WindowsRdpLookMotion? _softwareMotion;
        private int _softwareBatches;
        private long _injectedMotionUntil;
        private SessionInput? _captureInput;
        private int _captureConnectionGeneration;
        private LookInputQueue? _lookQueue;
        private Task? _previousLookCapture;
        private System.Drawing.Rectangle? _captureClip;
        private volatile object? _clipOwner;
        private IDisposable? _clipWatch;
        private bool _captureClipRefreshPending;
        private bool _captureReleasePending;
        private int _captureRequestId;
        internal int FreeLookCaptureId => Volatile.Read(ref _captureRequestId);
        internal bool OwnsForegroundWindow => Volatile.Read(ref _hotkeyWindows)?.IsForeground() == true;

        private bool HasFreeLookForeground => UsesFreeRdp
            ? _ownerWindow?.IsActive == true || OwnsForegroundWindow
            : _ownerWindow?.IsActive == true && OwnsForegroundWindow;

        // Neither an unlocked shield nor a live RDP connection implies keyboard ownership.
        internal bool HasLiveInput => IsCurrentHotkeySurface && !_captureReleasePending &&
            Volatile.Read(ref _releasePosted) == null && (UsesFreeRdp ? RdpSurfaceHasFocus :
                IsHotkeySurfaceReady && _ownerWindow?.IsActive == true &&
                Volatile.Read(ref _hotkeyWindows) is { } surface && surface.WindowsInputLoss() == null);
        internal bool OwnsForegroundFreeLook => _captured && !_disposed && IsVisible &&
            _captureConnectionGeneration == ConnectionGeneration && HasFreeLookForeground;
        private long _movementWithoutRawInputSince;
        private long _lastUnmatchedMoveAt;
        private const int RawInputLossTimeoutMs = 1000;
        private const int RawInputMovementGapMs = 250;

        /// <summary>锁定看门狗：自由视角下长时间没有任何输入事件就自动解锁。</summary>
        private IDisposable? _lockWatchdog;
        private DateTime _lastInputAt = DateTime.MinValue;
        private const int LockWatchdogSeconds = 45;

        /// <summary>
        /// 看门狗：自由视角下若连续 N 秒没有真实输入，自动解锁。
        /// 目的是"人已经离开/卡住"时也能恢复，不依赖键盘是否送到前台。
        ///
        /// ★ 处置：从独立 DispatcherTimer 改为 TickHub 统一节拍（5 秒一拍）。
        ///   保留在 UI 线程 —— 每拍只读两个字段 + 比较，无 IO；
        ///   真正落盘（watchdog.log）只在 45 秒超时那一拍发生一次，是安全关键
        ///   事件（必须同步可查），且 ReleaseCapture 要动 UI 状态。
        ///   读 _captured/_lastInputAt 若放后台线程会引入跨线程可见性问题，
        ///   收益却趋近于零（不是每秒 IO），故不迁后台。
        /// </summary>
        private void StartLockWatchdog()
        {
            if (_lockWatchdog != null) return;
            _lockWatchdog = TickHub.Register("RdpConsole.LockWatchdog", 5, OnWatchdogTick);
        }

        private void StopLockWatchdog()
        {
            try { _lockWatchdog?.Dispose(); } catch { }
            _lockWatchdog = null;
        }

        private void OnWatchdogTick()
        {
            if (!_captured)
            {
                StopLockWatchdog();
                return;
            }
            double idle = (DateTime.UtcNow - _lastInputAt).TotalSeconds;
            if (idle < LockWatchdogSeconds) return;
            Debug("看门狗：自由视角空闲 " + (int)idle + " 秒，自动解锁");
            InputActivity?.Invoke(this, "自由视角空闲超时，已自动解除锁定");
            ReleaseCapture("看门狗超时");
            ApplicationLog.WriteCritical("rdp-watchdog", $"自动解锁 idle={(int)idle}s");
        }

        /// <summary>Raw Input 位移回调：只入队，不做 IO。</summary>
        private void OnRawDelta(int dx, int dy)
        {
            if (!_captured || _captureReleasePending || !HasFreeLookForeground) return;
            if (!ReferenceEquals(Input, _captureInput) || !IsRelativeInputReady)
            {
                DeferCaptureRelease("相对输入通道断开");
                return;
            }
            if (Volatile.Read(ref _releasePosted) != null) return;
            var failure = CheckCapture(out var state);
            if (failure != null || state is not { Looking: true } || !_hookState.Touch(state))
            {
                DeferCaptureRelease($"前台输入授权失效 · 原始位移 · {failure ?? "授权变化"}");
                return;
            }
            Interlocked.Exchange(ref _movementWithoutRawInputSince, 0);
            _lastInputAt = DateTime.UtcNow;
            state.Software?.Raw(Environment.TickCount64);
            _lookQueue?.EnqueueMove(dx, dy);
        }

        private void StopLookInput()
        {
            var queue = _lookQueue;
            _lookQueue = null;
            if (queue == null) return;
            queue.Dispose();
            _previousLookCapture = queue.Completion;
        }

        private uint _scaleFactor = 100;
        private bool _hasConnected;
        private LowLevelMouseHook? _mouseHook;
        private Window? _ownerWindow;
        private bool _ownerHooked;

        /// <summary>系统热键：开启锁定时注册，按一下就退出（默认 Ctrl+Alt+Q）。</summary>
        private NativeHotkey? _escapeHotkey;
        private bool _hotkeyArmed;
        private int _hotkeyContext;
        private HotkeyWindows? _hotkeyWindows;
        internal bool HotkeyArmed
        {
            get => _hotkeyArmed;
            set
            {
                if (_hotkeyArmed == value) return;
                Interlocked.Increment(ref _hotkeyContext);
                // ★ 临时诊断：记录每一次翻转，用来回答"热键为什么判成非当前控制台"。
                InputTrace.Write("ARMED", "实例=" + _inst + " 会话=" + CurrentSessionId + " HotkeyArmed " + _hotkeyArmed + " → " + value
                    + " _activeState=" + _activeState + " IsVisible=" + _uiVisibleCache
                    + " ownerActive=" + _ownerActiveCache + " 调用方=" + InputTrace.Caller(3));
                Volatile.Write(ref _hotkeyArmed, value);
            }
        }
        private int _hotkeyToggleVersion;
        private readonly System.Collections.Generic.HashSet<string> _injectedButtons
            = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _inputUsable;
        private long _inputReadyAt;
        private SessionInput? _probingInput;
        private Task<(bool Usable, string Message)>? _inputReadiness;
        private int _inputGeneration;
        private int _connectionGeneration;
        private int _inputStartPending;

        // ★★ 临时诊断（交接文档 4.1 取证）★★ 定位代理建连约 2 秒后被断开的原因。
        // 只记录、不参与控制流。结论落定后连同 Services/InputTrace.cs 一起删除。
        private System.Diagnostics.Stopwatch? _traceSw;
        private static string TraceId(object? o) => o == null ? "null" : "#" + o.GetHashCode().ToString("X8");
        private bool _nativeRelativeMouse;
        private int _activeState; // 0=前台允许输入，1=后台/已撤销

        // ★ 临时诊断：每个 RdpConsole 一个稳定短标识，用来区分"到底哪个实例"。
        private readonly string _inst = "C" + Guid.NewGuid().ToString("N").Substring(0, 4);

        /// <summary>
        /// ★ 诊断专用：UI 属性的缓存副本。
        ///
        /// 为什么需要：IsVisible / _ownerWindow.IsActive 都是 **UI 线程专属**，
        /// 而 SET_ACTIVE / ARMED 这些埋点会在后台线程被调用（例如 Broker 服务更新后的
        /// InvalidateAgentConnection 路径）。直接读会抛
        /// "The calling thread cannot access this object because a different thread owns it."
        /// —— 实测中它把一次成功的投送判成了失败。
        ///
        /// 所以埋点**只读这两个 volatile 缓存**，由 UI 线程在 OnIsVisibleChanged /
        /// owner 状态变化时更新。读缓存永远不会抛异常。
        /// </summary>
        private volatile bool _uiVisibleCache;
        private volatile bool _ownerActiveCache;

        private void RefreshUiCache()
        {
            try
            {
                _uiVisibleCache = IsVisible;
                _ownerActiveCache = _ownerWindow?.IsActive == true;
            }
            catch { /* 不在 UI 线程时保持旧值 */ }
        }
        public void SetForegroundActive(bool active)
        {
            InputTrace.Write("SET_ACTIVE", "实例=" + _inst + " 会话=" + CurrentSessionId + " active=" + active
                + " 旧_activeState=" + _activeState + " 可见缓存=" + _uiVisibleCache
                + " 调用方=" + InputTrace.Caller(3));
            System.Threading.Interlocked.Exchange(ref _activeState, active ? 0 : 1);
            HotkeyArmed = active;
            if (!active)
            {
                ReleaseCapture("离开当前控制台");
                UninstallMouseHook();
                // ★ 不要在这里停注入代理。
                //   切到配置页只是"看不见"，会话和代理都还活着；
                //   停掉后切回来不会自动重建，表现为"按侧键没反应/进不去自由视角"。
                //   真正需要停止的场景（断开、销毁）由 Disconnect/Dispose 负责。
            }
            else
            {
                InstallMouseHook();
                EnsureToggleHotkey();
                PrewarmRelativeInput();
            }
            RefreshFreeRdpInteractionProtection();
        }

        private bool InputAllowed => _activeState == 0 && !_disposed && IsVisible && !FreeRdpDisplayStalled;

        /// <summary>
        /// 按「用户名 → 会话号」投送注入通道，**不需要先连 RDP**。
        ///
        /// 用途：多账号挂机时，没打开画面的账号也要有注入通道。
        /// RelayClient 只依赖会话号，与 RDP 控件是否连接无关。
        ///
        /// 返回 true = 已投送；false = 该账号当前无会话（未登录）。
        /// </summary>
        /// <summary>
        /// 会话发现后，等待多久再投送（给会话留出稳定时间）。
        ///
        /// ★ 从 12 秒降到 3 秒的依据（实测）：
        ///   · schtasks 创建任务 39ms、删除 23ms
        ///   · 代理启动到连回管道约 26ms
        ///   投送本身合计 &lt; 100ms，真正要等的是"会话桌面就绪"。
        ///   3 秒足够覆盖这段，且配合 2 秒扫描，会话出现后约 5 秒即可通道就绪。
        /// </summary>
        public const int SessionSettleSeconds = 3;

        private bool HasReadyInput(Account account, int sessionId) =>
            Input?.Relay is { } attached && attached.SessionId == sessionId &&
            ReferenceEquals(attached, RelayClient.ReadyFor(account, sessionId));

        public Task<bool> StartInputBySessionAsync(Func<bool>? authorize = null) =>
            StartInputBySessionAsync(authorize, 0);

        internal async Task<bool> StartInputBySessionAsync(Func<bool>? authorize, int expectedSessionId)
        {
            try
            {
                if (_disposed) { Debug("投送通道：已销毁"); return false; }
                if (!InjectEnabled) { Debug("投送通道：注入被禁用"); return false; }
                // ★ Account 在未连过 RDP 的 Console 上是 null（它只在 ConnectAsync 里赋值）。
                //   多账号挂机时后台账号可能从未连接，这里从外部绑定的账号兜底。
                var acc = Account ?? _boundAccount;
                if (acc == null) { Debug("投送通道失败：账号未绑定"); return false; }
                if (!CanDeliverLocalAgent(acc) || !RdpSessionOperation.IsAuthorized(authorize)) return false;
                Debug("投送通道：开始查询会话（账号 " + acc.UserName + "）");

                // ★ 这里只做「查会话 + 投送」，**不在这里等待**。
                //   会话稳定期由会话监控层统一计时（见 ConsolePage.ScanAndDeployAsync），
                //   否则两处各自计时会互相打架、重复等待。
                var sessions = await SessionService.QueryAsync().ConfigureAwait(true);
                if (!CanDeliverLocalAgent(acc) || !RdpSessionOperation.IsAuthorized(authorize)) return false;
                var s = SessionService.Find(sessions, acc.UserName);
                if (s == null || s.Id <= 0)
                {
                    Debug("投送通道：「" + acc.UserName + "」当前无会话，跳过");
                    return false;
                }

                if ((expectedSessionId > 0 && expectedSessionId != s.Id) ||
                    (acc.SessionId > 0 && acc.SessionId != s.Id)) return false;
                CurrentSessionId = s.Id;
                if (HasReadyInput(acc, s.Id)) return true;

                _ = BeginInputAsync(s.Id, acc, authorize);

                bool started = await WaitForRelayConnectedAsync(acc, s.Id, 8000, authorize).ConfigureAwait(false);
                if (!RdpSessionOperation.IsAuthorized(authorize) || !CanDeliverLocalAgent(acc)) return false;
                if (started)
                {
                    Debug("投送通道：「" + acc.UserName + "」已确认连接（会话 " + s.Id + "）");
                    return true;
                }

                Debug("投送通道：「" + acc.UserName + "」已发起，但未在 8 秒内确认连接");
                return false;
            }
            catch (Exception ex)
            {
                Debug("投送通道失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 等待注入通道真正连上（代理进程 + relay 管道都就绪）。
        /// 只做轮询观察，不主动探测管道（探测会占掉代理的单连接名额）。
        /// </summary>
        private async Task<bool> WaitForRelayConnectedAsync(Account account, int sessionId, int timeoutMs, Func<bool>? authorize)
        {
            long start = Environment.TickCount64;
            do
            {
                if (_disposed || CurrentSessionId != sessionId || !RdpSessionOperation.IsAuthorized(authorize)) return false;
                if (HasReadyInput(account, sessionId)) return true;
                if (System.Threading.Volatile.Read(ref _inputStartPending) == 0 && !ManualAgentMode.Enabled) return false;
                await Task.Delay(200).ConfigureAwait(false);
            } while (Environment.TickCount64 - start < timeoutMs);
            return false;
        }

        /// <summary>切回画面时调用：如果输入通道已断开，重建一次。</summary>
        public void EnsureInputRestored()
        {
            try
            {
                if (_disposed || !IsConnected) return;
                if (CurrentSessionId <= 0) return;
                var acc = Account;
                if (acc == null || !CanDeliverLocalAgent(acc) || HasReadyInput(acc, CurrentSessionId)) return;
                InputTrace.Write("ENSURE_RESTORE", "切回画面触发重建 会话=" + CurrentSessionId
                    + " 旧Input=" + TraceId(Input) + " IsConnected=" + IsConnected
                    + " 调用方=" + InputTrace.Caller(3));
                _ = StopInputAsync();
                BeginInput(CurrentSessionId, acc);
                Debug("切回画面：重建输入通道 会话=" + CurrentSessionId);
            }
            catch (Exception ex) { Debug("重建输入通道失败：" + ex.Message); }
        }

        // ── 通道自动重建 ─────────────────────────────────────────────────────

        // ★ 一次性退避定时器：改用 CancellationTokenSource + Task.Delay，
        //   不再新建 DispatcherTimer（AGENTS.md 性能约束）。
        private CancellationTokenSource? _rebuildCts;
        private int _rebuildAttempt;
        private const int MaxRebuildAttempts = 5;

        // ── P0-3：不可恢复错误停止无脑重试 ────────────────────────────────
        //
        // ★ 用户原话：「版本不对的情况下还在疯狂尝试注入，有意义吗？」
        //   旧逻辑：投送失败（含 AGENT_INVALID）一律 ScheduleInputRebuild 指数退避，
        //   每 10 秒重投一次、日志刷一遍。对「agent 缺失/版本不符/服务没装」这类
        //   硬错误，重试一万次结果也一样。
        //
        // ★ 状态机：
        //   投送失败 → ClassifyDeployFailure：
        //     · 不可恢复（Inspect 5 态非 Ready 且属于安装/版本类，或 message 命中
        //       已知 Broker 不可恢复码）→ HaltDeploy：日志只记一次、不再重排退避、
        //       挂 30s 自动恢复订阅（TickHub，非 DispatcherTimer）；
        //     · 可恢复（瞬时/超时/管道抖动）→ 维持既有退避重试。
        //   恢复入口（全部保留）：
        //     · 手动：重新连接 / 修复注入代理 / 重新检测 → BeginInput 入口先复检，
        //       Inspect == Ready 即放行（清 halted）；
        //     · 自动：_autoResumeTimer 周期 Inspect，Ready → ResetRebuildCounter()（
        //       _rebuildAttempt 归零）+ 重新投送，无需重启程序。
        private bool _deployHalted;
        private string _haltedReason = "";
        private string _haltLoggedKey = "";      // 同一原因只记一次日志
        private IDisposable? _autoResumeTimer;   // TickHub.RegisterBackground 句柄
        private int _resumeQueued;               // 0=空闲 1=已有恢复动作在 UI 队列

        /// <summary>自动恢复复检周期（秒）：与顶栏引擎周期复检同档（30~60s 红线内）。</summary>
        private const int DeployAutoResumeSeconds = 30;

        /// <summary>
        /// 投送失败是否不可恢复（重试无意义）。
        ///
        /// ★ 权威判据 = AgentSync.Inspect 的 5 态（t1/t2 收敛的单一口径）：
        ///   NotInstalled / AgentNeedsUpdate → 重投必失败（装/修才能解决）；
        ///   NotRunning → 重投也必失败（服务没跑，ensure 会被拒），
        ///     但服务可能很快被启回来 → 归入「停止重试 + 自动恢复」而非纯退避
        ///     （继续退避重投 = 每 10 秒刷一次失败日志，正是用户抱怨的刷屏）。
        ///   Ready → 失败是瞬时性的（管道抖动/超时/杀软）→ 可恢复。
        ///
        /// ★ message 兜底：Broker 的 Code 不会透传到 DeployAsync 的返回字符串
        ///   （只拼 Message 文案），所以按已知不可恢复码的人话文案做一次匹配，
        ///   命中即视为不可恢复——即使 Inspect 误报 Ready（例如服务在跑但 agent
        ///   刚被删，文件系统有延迟）也能停下来。
        ///   文案来源：Services/BrokerService.cs Fail(...) 与 Services/BrokerProtocol.cs
        ///   Fail(...) 的 AGENT_INVALID / INSTALL_INVALID / NOT_INSTALLED / SERVICE_OUTDATED。
        /// </summary>
        private static EngineState InspectDeliveryEngine(out string detail)
            => App.Config.Settings.UseBrokerChannel ? AgentSync.Inspect(out detail, out _)
                : SystemLauncher.InspectScheduledDeployment(out detail, out _);

        private static (bool unrecoverable, string reason) ClassifyDeployFailure(string message)
        {
            // ① Inspect 5 态（权威）
            try
            {
                EngineState st = InspectDeliveryEngine(out _);
                if (st == EngineState.NotInstalled) return (true, "Broker 服务未安装");
                if (st == EngineState.AgentNeedsUpdate) return (true, "注入代理缺失或版本不符");
                if (st == EngineState.ServiceNeedsUpdate) return (true, "Windows 服务需要更新");
                if (st == EngineState.ComponentsNeedUpdate) return (true, "Windows 服务与注入代理需要更新");
                if (st == EngineState.NotRunning) return (true, "Broker 服务已安装但未运行");
                if (st == EngineState.Error) return (true, "引擎状态异常");
            }
            catch { /* Inspect 失败不阻断分类，落到 message 匹配 */ }

            // ② message 文案兜底（Broker 不可恢复码的人话片段）
            if (message != null)
            {
                if (message.Contains("管理员代理缺失或版本不符")) return (true, "注入代理缺失或版本不符（AGENT_INVALID）");
                if (message.Contains("固定测试版目录")) return (true, "Broker 安装目录无效（INSTALL_INVALID）");
                if (message.Contains("Broker 服务未安装")) return (true, "Broker 服务未安装（NOT_INSTALLED）");
                if (message.Contains("注入代理") && message.Contains("低于最低"))
                    return (true, "注入代理缺失或版本不符");
                if (message.Contains("版本过低") || message.Contains("最低要求")) return (true, "Broker 服务版本过低（SERVICE_OUTDATED）");
            }
            return (false, "");
        }

        /// <summary>
        /// 停止自动重试并进入「待恢复」状态：
        /// · 日志每个原因只记一次（不刷屏）；
        /// · InputActivity 给出可执行指引；
        /// · 挂 30s 自动恢复订阅（Inspect 回 Ready 即重投，_rebuildAttempt 归零）。
        /// 幂等：重复调用（多账号连环失败）只更新已有状态，不重复挂订阅。
        /// </summary>
        private void HaltDeploy(string reason, string rawMessage)
        {
            if (_disposed) return;
            bool firstForThisReason = _haltLoggedKey != reason;
            _deployHalted = true;
            _haltedReason = reason;

            if (firstForThisReason)
            {
                _haltLoggedKey = reason;
                // ★ 只记一次：P0-3 的核心诉求。换原因（如服务停→agent 版本不符）才再记。
                LogBus.Warn("投送已暂停（不可恢复错误，停止自动重试）",
                    "会话 " + CurrentSessionId + " · " + reason
                    + (string.IsNullOrWhiteSpace(rawMessage) ? "" : "\n原始错误：" + rawMessage)
                    + "\n指引：修复后点「重新连接」，或在设置页点「修复注入代理」；每 "
                    + DeployAutoResumeSeconds + " 秒自动复检，恢复后自动重投。");
            }

            // 指引走 InputActivity（会话级状态栏），每轮失败一条可接受（用户主动重连场景少），
            // 但连续多账号时也会收敛：_deployHalted 已置位，BeginInput 入口会拦掉后续重投。
            InputActivity?.Invoke(this, "注入已暂停：" + reason + " · 修复后点「重新连接」或等待自动恢复（" + DeployAutoResumeSeconds + "s 复检）");

            // 取消挂起中的退避重建（halted 期间不再退避重投）
            try { _rebuildCts?.Cancel(); } catch { }
            try { _rebuildCts?.Dispose(); } catch { }
            _rebuildCts = null;

            StartAutoResumeWatch();
        }

        /// <summary>
        /// 挂自动恢复订阅（幂等）：30 秒一次 Inspect，Ready → 恢复重投。
        /// ★ 必须走 TickHub.RegisterBackground（AGENTS.md 性能约束 1），
        ///   每个 halted Console 只挂一个；Dispose / 恢复时释放。
        /// </summary>
        private void StartAutoResumeWatch()
        {
            if (_autoResumeTimer != null || _disposed) return;
            try
            {
                _autoResumeTimer = TickHub.RegisterBackground("DeployAutoResume", DeployAutoResumeSeconds, () =>
                {
                    try
                    {
                        if (_disposed || !_deployHalted) return;
                        EngineState st = InspectDeliveryEngine(out string detail);
                        if (st is not (EngineState.Ready or EngineState.ChannelDown)) return;
                        // 修好了 → 回 UI 线程恢复投送
                        if (Interlocked.CompareExchange(ref _resumeQueued, 1, 0) != 0) return;
                        try
                        {
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                _resumeQueued = 0;
                                try { AutoResumeDeploy(detail); }
                                catch (Exception ex) { Debug("自动恢复异常：" + ex.Message); }
                            }));
                        }
                        catch { _resumeQueued = 0; }
                    }
                    catch { /* 复检失败不影响下一拍 */ }
                });
            }
            catch (Exception ex) { Debug("挂自动恢复订阅失败：" + ex.Message); }
        }

        /// <summary>
        /// 自动恢复：引擎回到 Ready → 清 halted、_rebuildAttempt 归零、重新投送。
        /// 在 UI 线程执行（由 StartAutoResumeWatch 的订阅回调投递）。
        /// </summary>
        private void AutoResumeDeploy(string readyDetail)
        {
            if (_disposed || !_deployHalted) return;
            if (CurrentSessionId <= 0 || Account == null) { StopAutoResumeWatch(); return; }
            _deployHalted = false;
            _haltedReason = "";
            StopAutoResumeWatch();
            // ★ _rebuildAttempt 归零点（恢复入口之一，与 :844 / ResetRebuildCounter 同语义）：
            //   既有 :844 是「重建后发现通道已连」归零；这里是「引擎修复后重新起跑」归零。
            ResetRebuildCounter();
            LogBus.Info("投送自动恢复", "引擎判据已恢复就绪（" + readyDetail + "）会话 " + CurrentSessionId + "，重新投送");
            InputActivity?.Invoke(this, "引擎已恢复，正在重新投送注入代理…");
            BeginInput(CurrentSessionId, Account);
        }

        /// <summary>停掉自动恢复订阅（恢复 / 断开 / Dispose 时调用）。</summary>
        private void StopAutoResumeWatch()
        {
            var t = _autoResumeTimer;
            _autoResumeTimer = null;
            try { t?.Dispose(); } catch { }
        }

        /// <summary>
        /// 手动恢复入口（「重新连接」/「修复注入代理」/「重新检测」后的重连）：
        /// halted 状态下先复检引擎，Ready → 清标志 + _rebuildAttempt 归零 + 立即重投；
        /// 仍非 Ready → 提示卡点（不投送，不刷日志——原因在 HaltDeploy 已记过一次）。
        /// Inspect 纯读取，放后台线程；结论回 UI 线程执行。
        /// </summary>
        private async Task ResumeIfEngineReadyAsync(int sessionId, Account account)
        {
            try
            {
                EngineState st = await Task.Run(() => InspectDeliveryEngine(out _)).ConfigureAwait(true);
                if (st is not (EngineState.Ready or EngineState.ChannelDown))
                {
                    // 仍卡在不可恢复状态：只回 UI 提示，不再投送、不再记日志（已记过）。
                    InputActivity?.Invoke(this, "注入仍暂停：" + _haltedReason
                        + " · 修复后点「重新连接」，或等待自动恢复（" + DeployAutoResumeSeconds + "s 复检）");
                    return;
                }
                _deployHalted = false;
                _haltedReason = "";
                StopAutoResumeWatch();
                // ★ _rebuildAttempt 归零点（手动恢复入口）：引擎修好了，从第一次退避重新起跑。
                ResetRebuildCounter();
                LogBus.Info("投送恢复（手动入口）", "引擎判据已就绪，会话 " + sessionId + " 重新投送");
                InputActivity?.Invoke(this, "引擎已恢复，正在重新投送注入代理…");
                BeginInput(sessionId, account);
            }
            catch (Exception ex)
            {
                Debug("复检恢复失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 安排一次通道重建（指数退避，最多 5 次）。
        /// 触发来源：relay 断开事件、连接后探测失败。
        /// </summary>
        private void ScheduleInputRebuild(string reason)
        {
            try
            {
                if (_disposed || !IsConnected) return;
                if (Account is { } acc && HasReadyInput(acc, CurrentSessionId)) return;
                if (CurrentSessionId <= 0) return;

                // ★ P0-3：不可恢复错误已停止重试 → 一切退避重建都暂停，
                //   恢复统一走 HaltDeploy 挂的自动复检 / 手动入口。
                //   （否则「通道断开」等旧路径仍会在 halted 期间重投。）
                if (_deployHalted) return;

                if (_rebuildAttempt >= MaxRebuildAttempts)
                {
                    Debug("通道重建已达上限（" + MaxRebuildAttempts + " 次），停止重试：" + reason);
                    InputActivity?.Invoke(this, "注入通道重建失败，请点「重新连接」");
                    return;
                }
                _rebuildAttempt++;

                // 退避：2s、4s、8s、16s、30s
                int delayMs = Math.Min(30000, 2000 * (1 << (_rebuildAttempt - 1)));
                Debug("安排通道重建 #" + _rebuildAttempt + "（" + reason + "），" + delayMs + "ms 后执行");

                _rebuildCts?.Cancel();
                _rebuildCts?.Dispose();
                _rebuildCts = new CancellationTokenSource();
                var cts = _rebuildCts;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    // ★ 退避在后台线程等待；到点后回到 UI 线程执行重建动作。
                    try
                    {
                        if (Dispatcher.HasShutdownStarted) return;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (cts.IsCancellationRequested) return;
                            try
                            {
                                if (_disposed || !IsConnected) return;
                                if (Account is { } bound && HasReadyInput(bound, CurrentSessionId)) { _rebuildAttempt = 0; return; }
                                Debug("执行通道重建 #" + _rebuildAttempt);
                                InputActivity?.Invoke(this, "正在重建注入通道…");
                                EnsureInputRestored();
                            }
                            catch (Exception ex) { Debug("通道重建异常：" + ex.Message); }
                        }));
                    }
                    catch { }
                });
            }
            catch (Exception ex) { Debug("安排重建失败：" + ex.Message); }
        }

        /// <summary>通道恢复正常时清零重试计数。</summary>
        private void ResetRebuildCounter()
        {
            _rebuildAttempt = 0;
        }

        internal int HotkeyContext => Volatile.Read(ref _hotkeyContext);

        private bool IsHotkeySurfaceReady => !_disposed && IsVisible && _host.IsVisible
            && _nativeVisibleState != false && !_hostDisabled && !ShieldLocked
            && _ownerWindow is { IsVisible: true } owner && owner.WindowState != WindowState.Minimized;

        /// <summary>键盘焦点必须落在前台窗口的这个 ActiveX 画面。</summary>
        public bool RdpSurfaceHasFocus => UsesFreeRdp ? FreeRdpHasKeyboardFocus()
            : IsHotkeySurfaceReady && Volatile.Read(ref _hotkeyWindows)?.HasFocus() == true;

        internal bool RdpSurfaceContainsPoint(int x, int y)
            => IsHotkeySurfaceReady && Volatile.Read(ref _hotkeyWindows)?.HitTest(x, y) == true;

        internal bool IsCurrentHotkeySurface => Volatile.Read(ref _hotkeyArmed) && Volatile.Read(ref _activeState) == 0;

        public bool CanUseToggleHotkey => !NativeHotkey.HotkeysSuppressed && IsCurrentHotkeySurface
            && (_captured || IsConnected) && RdpSurfaceHasFocus;

        private bool CanUseMouseToggleHotkey(int x, int y)
            => !NativeHotkey.HotkeysSuppressed && IsCurrentHotkeySurface
                && (_captured || IsConnected) && RdpSurfaceContainsPoint(x, y);

        private bool CanUseMouseToggleHotkey()
            => GetCursorPos(out var point) && CanUseMouseToggleHotkey(point.X, point.Y);

        private void UpdateHotkeyWindows()
        {
            IntPtr owner = _ownerWindow == null ? IntPtr.Zero : new System.Windows.Interop.WindowInteropHelper(_ownerWindow).Handle;
            IntPtr surface = _freeRdp is { } client ? client.InputWindow
                : _ax?.IsHandleCreated == true ? _host.Handle : IntPtr.Zero;
            var current = Volatile.Read(ref _hotkeyWindows);
            if (current is not null && current.Owner == owner && current.Surface == surface) return;
            Volatile.Write(ref _hotkeyWindows, new HotkeyWindows(owner, surface));
            Interlocked.Increment(ref _hotkeyContext);
        }

        /// <summary>原始鼠标相对位移的倍率。</summary>
        public double LookSensitivity { get; set; } = AppSettings.DefaultLookSensitivity;

        /// <summary>把全局 RDP 交互设置立即应用到已打开的画面。</summary>
        public void ApplyGlobalSettings()
        {
            if (Account != null) _freeRdp?.SetScaleMode(Account.RdpScaleMode);
            RefreshFreeRdpInteractionProtection();
            LookSensitivity = App.Config.Settings.LookSensitivity > 0
                ? App.Config.Settings.LookSensitivity : AppSettings.DefaultLookSensitivity;
            ToggleHotkey = App.Config.Settings.LockHotkey;
            CaptureOnClick = App.Config.Settings.RdpCaptureOnClick;
            UpdateFileDropRegistration();
            if (!CaptureOnClick)
            {
                _pointerCaptured = true;
                PointerCaptureEnabled = true;
            }
            // ★ _captureWatch 已移除：释放态光标出界检测改为事件驱动（见
            //   WatchPointerCaptureEventDriven）。这里不再创建 60ms 轮询定时器。
        }

        private string _toggleHotkey = "Ctrl+Alt+Q";

        /// <summary>锁定开关的热键。改了会重新注册。</summary>
        public string ToggleHotkey
        {
            get => _toggleHotkey;
            set
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                string requested = value.Trim();
                if (HotkeySpec.Parse(requested)?.IsBareEscape == true) requested = "Ctrl+Alt+Q";
                if (requested == _toggleHotkey) return;
                _toggleHotkey = requested;
                Interlocked.Increment(ref _hotkeyContext);

                var old = _escapeHotkey;
                _escapeHotkey = null;
                try { old?.Dispose(); } catch { }

                EnsureToggleHotkey();
            }
        }

        public ConsoleInputMode InputMode { get; private set; } = ConsoleInputMode.Pointer;

        public event Action<RdpConsole, ConsoleInputMode>? InputModeChanged;

        /// <summary>
        /// 接管画面区域的鼠标。
        ///
        /// ★ 为什么用全局钩子：RDP 的 ActiveX 控件吞掉全部鼠标输入，
        ///   WinForms/WPF 事件都收不到（见 HANDOFF 11.8）。
        ///
        /// ★ 安全底线（第一版踩过的坑，务必保持）：
        ///   1. 默认**不接管**（完全放行给 RDP），用户主动按热键才进入锁定；
        ///   2. 捕获期间注册系统热键 Ctrl+Alt+Q，任何时候都能逃出来；
        ///   3. 窗口最小化 / 失去焦点 / 不可见 → 立刻释放；
        ///   4. 钩子单例，重复安装直接忽略（第一版泄漏了 8 个）。
        /// </summary>
        private void HookInput()
        {
            _host.SizeChanged += (s, e) =>
            {
                QueueCaptureClipRefresh();
                if (_fullScreenViewportPending || ViewportScreenRect() is not { } rect) return;
                SyncMapperViewport(rect.width, rect.height);
                ScheduleViewportResize(rect.width, rect.height);

                // ★ 拉伸模式：窗口变大后必须让控件重新按宿主尺寸铺开。
                //
                //   SmartSizing 是**连接时**的设备属性，窗口尺寸变化**不会**自动重算，
                //   于是远端 1920x1080 的内容停在左上角，多出来的部分露出底色
                //   —— 这就是用户看到的"最大化后画面不跟着放大、四周有灰边"。
                //   这里在尺寸稳定后重新应用一次，不改远端分辨率（用户要求固定 1 模式）。
                ScheduleStretchRefit();
            };

            Loaded += (_, __) =>
            {
                // ★ 必须走 ApplyGlobalSettings 而不是只赋 CaptureOnClick：
                //   热键（ToggleHotkey）和灵敏度都在里面同步。
                //   原来这里只设了 CaptureOnClick，导致 ToggleHotkey 永远是字段初值
                //   "Ctrl+Alt+Q"，用户在通用设置里改的热键根本不生效（实测日志：
                //   EnsureToggleHotkey spec='Ctrl+Alt+Q' parsed=Ctrl+Alt+Q，而配置里是 Ctrl+Alt+K）。
                ApplyGlobalSettings();

                AttachOwnerWindow();
                InstallMouseHook();
                EnsureToggleHotkey();
            };

            IsVisibleChanged += (_, __) =>
            {
                SyncFreeRdpFrameWatch();
                QueueCaptureClipRefresh();
                Interlocked.Increment(ref _hotkeyContext);
                RefreshUiCache();
                // ★ 恢复分支**不能**再要求 _activeState == 0。★★
                //
                //   实测（input-trace 2026-11-20 03:37）：
                //     03:37:41.506 SetForegroundActive(false) → _activeState=1、HotkeyArmed=False
                //     03:38:00.383 画面重新可见，_activeState 仍是 1
                //     03:38:02.162 HOTKEY_DENY 原因=HotkeyArmed=False
                //   隐藏分支把 _activeState 置 1，恢复分支又要求它是 0 ——
                //   **一旦隐藏过一次就永远恢复不了**，这是个自锁。
                //
                //   现在：变可见时无条件装上钩子、确保热键已注册。
                //   至于"谁是前台"，由 ConsolePage 在页面恢复时显式指定
                //   （见 ConsolePage.IsVisibleChanged 里的 SetForegroundActive(true)），
                //   本类不再自己推断，避免两处互相打架。
                if (IsVisible)
                {
                    _freeRdp?.NotifyViewportShown();
                    InstallMouseHook();
                    EnsureToggleHotkey();
                    PrewarmRelativeInput();
                    RefreshFreeRdpInteractionProtection();
                }
                else if (!IsVisible)
                {
                    // 调整保护层时可短暂隐藏画面。自由视角要保留 Raw Input 和原生鼠标拦截。
                    // 真的切页或切画面由外层 SetForegroundActive(false) 结束捕获。
                    if (_captured) return;
                    SetForegroundActive(false);
                }
            };

            Unloaded += (_, __) =>
            {
                ReleaseCapture("卸载");
                UninstallMouseHook();
                DetachOwnerWindow();
            };
        }

        private void AttachOwnerWindow()
        {
            var w = Window.GetWindow(this);
            if (w == null || (ReferenceEquals(w, _ownerWindow) && _ownerHooked)) return;

            DetachOwnerWindow();
            _ownerWindow = w;
            _ownerHooked = true;
            _ownerWindow.Activated += OnOwnerActivated;
            _ownerWindow.Deactivated += OnOwnerDeactivated;
            _ownerWindow.StateChanged += OnOwnerStateChanged;
            _ownerWindow.LocationChanged += OnOwnerLocationChanged;
            _ownerWindow.DpiChanged += OnOwnerDpiChanged;
            _ownerWindow.Closing += OnOwnerClosing;
            UpdateHotkeyWindows();
        }

        private void DetachOwnerWindow()
        {
            if (_ownerWindow != null && _ownerHooked)
            {
                _ownerWindow.Activated -= OnOwnerActivated;
                _ownerWindow.Deactivated -= OnOwnerDeactivated;
                _ownerWindow.StateChanged -= OnOwnerStateChanged;
                _ownerWindow.LocationChanged -= OnOwnerLocationChanged;
                _ownerWindow.DpiChanged -= OnOwnerDpiChanged;
                _ownerWindow.Closing -= OnOwnerClosing;
            }
            _ownerHooked = false;
            _ownerWindow = null;
            Volatile.Write(ref _hotkeyWindows, null);
            Interlocked.Increment(ref _hotkeyContext);
        }

        private void OnOwnerActivated(object? sender, EventArgs e)
        {
            if (IsVisible)
            {
                UpdateHotkeyWindows();
                InstallMouseHook();
                EnsureToggleHotkey();
                PrewarmRelativeInput();
                RefreshFreeRdpInteractionProtection();
            }
        }
        private void OnOwnerDeactivated(object? sender, EventArgs e)
        {
            Interlocked.Increment(ref _hotkeyContext);
            ReleasePointerCapture();
            try { ShieldRearmRequested?.Invoke(this); } catch { }
            ReleaseCapture("窗口失去焦点");
            UninstallMouseHook();
            RefreshFreeRdpInteractionProtection();
        }
        private void OnOwnerStateChanged(object? sender, EventArgs e)
        {
            if (_ownerWindow?.WindowState != WindowState.Normal) ReleaseCapture("窗口状态变化");
            else QueueCaptureClipRefresh();
            RefreshFreeRdpInteractionProtection();
        }
        private void OnOwnerLocationChanged(object? sender, EventArgs e) => QueueCaptureClipRefresh();
        private void OnOwnerDpiChanged(object? sender, DpiChangedEventArgs e) => QueueCaptureClipRefresh();
        private void OnOwnerClosing(object? sender, System.ComponentModel.CancelEventArgs e) => ReleaseCapture("窗口关闭");

        /// <summary>
        /// 画面在屏幕上的有效矩形（**全部是物理像素**）。
        ///
        /// ★ 必须用 PointToScreen 算尺寸，不能用 ActualWidth：
        ///   ActualWidth 是 DIP，本机 150% DPI 下只有物理像素的 2/3。
        ///   混用会让换算比例错掉，表现就是「点下去光标跳到别处」。
        /// </summary>
        private (int left, int top, int width, int height)? ViewportScreenRect()
        {
            try
            {
                if (_host == null || !IsVisible || !_host.IsVisible) return null;
                if (_host.ActualWidth < 4 || _host.ActualHeight < 4) return null;

                var w = _ownerWindow ?? Window.GetWindow(this);
                if (w == null || !w.IsVisible) return null;
                if (w.WindowState == WindowState.Minimized) return null;
                if (_freeRdp is { InputWindow: var input } && input != 0)
                    return FreeRdpViewportScreenRect(input);

                var tl = _host.PointToScreen(new Point(0, 0));
                var br = _host.PointToScreen(new Point(_host.ActualWidth, _host.ActualHeight));

                int left = (int)Math.Round(tl.X);
                int top = (int)Math.Round(tl.Y);
                int width = (int)Math.Round(br.X) - left;
                int height = (int)Math.Round(br.Y) - top;
                if (width < 4 || height < 4) return null;
                var viewport = new System.Drawing.Rectangle(left, top, width, height);
                if (!System.Windows.Forms.SystemInformation.VirtualScreen.IntersectsWith(viewport)) return null;

                return (left, top, width, height);
            }
            catch { return null; }
        }

        // All WPF / COM reads stay on the UI dispatcher. The input thread only
        // checks this short-lived grant, the current HWND and generation counters.
        private sealed record HookState(HotkeyWindows Windows, int Generation, int Context, int Capture,
            bool Looking, bool NativeRelative, bool RelayReady, bool WatchPointer, bool FreeRdp,
            HotkeySpec? Toggle, WindowsRdpLookMotion? Software);
        private readonly InputSnapshot<HookState> _hookState = new();
        private IDisposable? _hookPulse;
        private string? _parsedToggle;
        private HotkeySpec? _hookToggle;
        private int _watchPosted;
        private HookState? _releasePosted;
        private int _mouseCapture = -1;

        private void PublishHookState()
        {
            if (_mouseHook == null || !IsCurrentHotkeySurface || !IsHotkeySurfaceReady ||
                _captureReleasePending || (!_captured && !IsConnected))
            {
                _hookState.Publish(null);
                return;
            }
            UpdateHotkeyWindows();
            if (_hotkeyWindows is not { } windows) { _hookState.Publish(null); return; }
            if (_parsedToggle != ToggleHotkey)
            {
                _parsedToggle = ToggleHotkey;
                _hookToggle = HotkeySpec.Parse(_parsedToggle);
            }
            bool relay = _captured && _lookQueue != null && ReferenceEquals(Input, _captureInput) && IsRelativeInputReady;
            bool watch = CaptureOnClick && _pointerCaptured && !_captured;
            var state = _hookState.Last;
            if (state == null || !ReferenceEquals(state.Windows, windows) || state.Generation != ConnectionGeneration ||
                state.Context != HotkeyContext || state.Capture != FreeLookCaptureId || state.Looking != _captured ||
                state.NativeRelative != _nativeRelativeMouse || state.RelayReady != relay ||
                state.WatchPointer != watch || state.FreeRdp != UsesFreeRdp || state.Toggle != _hookToggle ||
                state.Software != _softwareMotion)
                state = new(windows, ConnectionGeneration, HotkeyContext, FreeLookCaptureId, _captured,
                    _nativeRelativeMouse, relay, watch, UsesFreeRdp, _hookToggle, _softwareMotion);
            _hookState.Publish(state);
        }

        private string? InvalidGrant(HookState state)
        {
            if (!IsCurrentHotkeySurface || _hostDisabled) return "画面已停用";
            if (state.Generation != ConnectionGeneration) return "连接代次变化";
            if (state.Capture != FreeLookCaptureId) return "接管代次变化";
            if (state.Context != HotkeyContext) return "输入上下文变化";
            return ReferenceEquals(state.Windows, Volatile.Read(ref _hotkeyWindows)) ? null : "画面窗口变化";
        }

        private bool CurrentGrant(HookState state) => InvalidGrant(state) == null;

        private string? CheckCapture(out HookState? state)
        {
            var current = _hookState.Read(out state, out var age);
            if (current == null)
                return state == null ? "授权已撤销" : $"授权刷新超时 {age} ms";
            return InvalidGrant(current) ?? (current.Windows.IsForeground() ? null : "前台窗口变化");
        }

        private void RefreshInputGrant()
        {
            // The OS can change input ownership while WPF still considers the
            // window active. Check even if no further mouse or keyboard events arrive.
            if (_captured && !_captureReleasePending && !UsesFreeRdp)
            {
                string? failure = Volatile.Read(ref _hotkeyWindows) is { } windows
                    ? windows.WindowsInputLoss() : "远程画面句柄丢失";
                if (failure == null && !_nativeRelativeMouse)
                {
                    if (_lookQueue == null || _lookQueue.Completion.IsCompleted)
                        failure = "相对位移发送队列已停止";
                    else if (_lookQueue.ConsecutiveMoveFailures >= 3)
                        failure = "相对位移连续发送失败";
                }
                if (failure == null && !_nativeRelativeMouse &&
                    (_clipOwner is not { } owner || !CursorClip.Clip.StillOwns(owner)))
                    failure = "系统光标限制已改变";
                if (failure != null)
                {
                    DeferCaptureRelease(failure);
                    return;
                }
            }
            // A delayed callback must not silently re-arm a timed-out capture.
            if (_captured && _captureConnectionGeneration != ConnectionGeneration)
            {
                DeferCaptureRelease("前台输入授权失效 · 连接代次变化");
                return;
            }
            if (_captured && !_captureReleasePending &&
                _hookState.Read(out var prior, out var age) == null && prior is { Looking: true } &&
                prior.Capture == FreeLookCaptureId && prior.Generation == ConnectionGeneration)
            {
                DeferCaptureRelease($"前台输入授权失效 · 界面刷新超时 {age} ms");
                return;
            }
            PublishHookState();
        }

        internal bool CanReceiveHook((int X, int Y)? point = null, bool requireCapture = false)
        {
            if (NativeHotkey.HotkeysSuppressed || _hookState.Read() is not { } state || !CurrentGrant(state))
                return false;
            if (requireCapture) return state.Looking && state.Windows.IsForeground();
            return point is { } p ? state.Windows.HitTest(p.X, p.Y) : state.Windows.HasFocus(state.FreeRdp);
        }

        private void PostCaptureRelease(HookState state, string reason)
        {
            if (state.Capture != FreeLookCaptureId || state.Generation != ConnectionGeneration ||
                Interlocked.CompareExchange(ref _releasePosted, state, null) != null) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _releasePosted, null, state), state)) return;
                if (_captured && state.Capture == FreeLookCaptureId && state.Generation == ConnectionGeneration)
                    DeferCaptureRelease(reason);
            }));
        }

        private void InstallMouseHook()
        {
            if (!IsCurrentHotkeySurface || _disposed || !IsVisible || _ownerWindow == null || !_ownerWindow.IsActive) return;
            if (_mouseHook != null) { PublishHookState(); return; }
            try
            {
                var hook = new LowLevelMouseHook();
                hook.Handler = OnGlobalMouse;
                if (!hook.Install()) { Debug("全局鼠标钩子安装失败"); return; }
                _mouseHook = hook;
                _hookPulse = TickHub.RegisterInputRefresh(Dispatcher, RefreshInputGrant);
                PublishHookState();
                Debug("全局鼠标钩子已安装");
            }
            catch (Exception ex) { Debug("安装鼠标钩子异常：" + ex.Message); }
        }

        private void UninstallMouseHook()
        {
            // 本方案不隐藏、不定位、不裁剪本机光标，也不修改系统鼠标加速。
            _hookState.Publish(null);
            _hookPulse?.Dispose();
            _hookPulse = null;

            var hk = _escapeHotkey;
            _escapeHotkey = null;
            try { hk?.Dispose(); } catch { }

            var h = _mouseHook;
            _mouseHook = null;
            try { h?.Dispose(); } catch { }

            // 钩子卸载后看门狗已无意义，必须停掉，避免隐藏页继续计时。
            StopLockWatchdog();
        }

        /// <summary>切换输入模式。进入自由视角前会先确认一切就绪。</summary>
        public void SetInputMode(ConsoleInputMode mode) => SetInputMode(mode, null);

        private void SetInputMode(ConsoleInputMode mode, Func<bool>? stillOwnsShortcut)
        {
            if (mode == ConsoleInputMode.FreeLook && _captured) return;
            int requestId = ++_captureRequestId;
            // ★★ 这里曾经是同步方法，内部用 GetAwaiter().GetResult() 等管道探测，
            //   代理异常时不能阻塞 UI 和退出热键。
            //   现在：热点路径（退出/已就绪）同步直达，只有"需要重新探测"才异步。
            InputTrace.Write("SET_MODE", "请求切换模式 会话=" + CurrentSessionId + " target=" + mode
                + " 当前=" + InputMode + " _captured=" + _captured
                + " _inputUsable=" + _inputUsable + " Input=" + TraceId(Input)
                + " relayConnected=" + (Input?.Relay.IsConnected) + " 调用方=" + InputTrace.Caller(3));

            var (done, ok, message) = TrySetInputModeNow(mode);
            if (done)
            {
                if (!ok) InputActivity?.Invoke(this, message);
                return;
            }

            // 只可能是 FreeLook 且 _inputUsable 为 false：放到后台探测，UI 永不阻塞
            SetInputModeAsync(requestId, stillOwnsShortcut);
        }

        /// <summary>
        /// 能当场决定的部分。返回 done=false 表示"需要异步探测"。
        /// 退出（Pointer）分支永远 done=true —— 无论如何都要让人能挣脱。
        /// </summary>
        private (bool done, bool ok, string message) TrySetInputModeNow(ConsoleInputMode mode)
        {
            if (mode == ConsoleInputMode.FreeLook && Account != null && !UsesLocalSession(Account))
            {
                if (_captured) ReleaseCapture("局域网账号");
                return (true, false, "此远端画面使用 RDP 的键鼠输入。");
            }
            if (mode == InputMode && (mode != ConsoleInputMode.FreeLook || _captured))
                return (true, true, mode == ConsoleInputMode.FreeLook ? "已进入自由视角" : "已切回指针模式");

            if (mode != ConsoleInputMode.FreeLook)
            {
                // ★ 退出无条件放行（原语义保留）：不检查连接、不检查标志。
                ReleaseCapture("手动切换");
                return (true, true, "已切回指针模式");
            }

            // 相对注入不可用时不能吞掉本机鼠标，但也不能被一个"过期缓存"永久挡住。
            if (!IsConnected || Input == null || !Input.Relay.IsConnected)
                return (true, false, "相对输入通道尚未连接，不能进入自由视角。请等待「注入就绪」。");

            if (!HasFreshInputProbe)
            {
                Debug("输入标志为 false，转后台探测");
                return (false, false, "");
            }

            bool captured = BeginCapture("手动切换", out string message);
            return (true, captured, message);
        }

        /// <summary>后台探测后完成进入自由视角；探测期间 UI 线程可以做任何事。</summary>
        private async void SetInputModeAsync(int requestId, Func<bool>? stillOwnsShortcut)
        {
            bool usable = false;
            string why = "";
            var probing = Input;

            try
            {
                if (probing == null) return;
                (usable, why) = await ProbeRelativeInputAsync(probing).ConfigureAwait(true);
            }
            catch (Exception ex) { why = "异常：" + ex.Message; }
            Debug("重新探测结果 usable=" + usable + " · " + why);

            if (_disposed || requestId != _captureRequestId) return;

            // ★ 探测期间通道可能被替换、会话可能切走、用户可能已经放弃进入：
            //   结果只对"发起探测的那条通道"有效，否则会把旧结论写进新状态。
            if (!ReferenceEquals(Input, probing) || stillOwnsShortcut?.Invoke() == false)
            {
                Debug("探测结果作废：输入上下文已变化");
                return;
            }
            SetInputReadiness(usable);
            if (!usable)
            {
                InputActivity?.Invoke(this, "相对输入通道尚未就绪 · " + why);
                Debug("拒绝进入自由视角：探测后仍不可用");
                return;
            }
            if (!BeginCapture("异步探测完成", out string message))
                InputActivity?.Invoke(this, message);
        }

        private bool HasFreshInputProbe => _inputUsable && Environment.TickCount64 - _inputReadyAt < 2000;

        private void SetInputReadiness(bool usable)
        {
            _inputUsable = usable;
            if (usable) _inputReadyAt = Environment.TickCount64;
        }

        private async void PrewarmRelativeInput()
        {
            if (!Dispatcher.CheckAccess())
            {
                try { if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(PrewarmRelativeInput)); }
                catch (InvalidOperationException) { }
                return;
            }
            if (HasFreshInputProbe || !InputAllowed || !IsConnected || _ownerWindow?.IsActive != true
                || Input is not { } input || !input.Relay.IsConnected) return;
            if (ReferenceEquals(_probingInput, input) && _inputReadiness is { IsCompleted: false }) return;

            var (usable, why) = await ProbeRelativeInputAsync(input).ConfigureAwait(true);
            if (!ReferenceEquals(Input, input) || !InputAllowed || !IsConnected) return;
            SetInputReadiness(usable && input.Relay.IsConnected);
            if (_inputUsable) ResetRebuildCounter();
            InputTrace.Write("PROBE", "会话=" + CurrentSessionId + " usable=" + _inputUsable + " why=" + why
                + " 距投送开始=" + (_traceSw == null ? "n/a" : _traceSw.ElapsedMilliseconds + "ms"));
            InputActivity?.Invoke(this, (_inputUsable ? "注入就绪 · " : "注入待命 · ") + why);
        }

        private Task<(bool Usable, string Message)> ProbeRelativeInputAsync(SessionInput input)
        {
            if (ReferenceEquals(_probingInput, input) && _inputReadiness is { IsCompleted: false }) return _inputReadiness;
            _probingInput = input;
            return _inputReadiness = ProbeRelativeInputUntilReadyAsync(input);
        }

        private async Task<(bool Usable, string Message)> ProbeRelativeInputUntilReadyAsync(SessionInput input)
        {
            (bool Usable, string Message) result = (false, "相对输入通道已变化");
            int legacyAttempts = 0;
            foreach (int delay in new[] { 0, 125, 375, 1000, 1750 })
            {
                if (delay != 0) await Task.Delay(delay).ConfigureAwait(true);
                if (!ReferenceEquals(Input, input) || !InputAllowed || !IsConnected || !input.Relay.IsConnected) break;
                try { result = await input.CheckUsableAsync().ConfigureAwait(true); }
                catch (Exception ex) { result = (false, ex.Message); }
                if (result.Usable) break;
                if (input.UsesLegacyReadiness && ++legacyAttempts >= 2) break;
            }
            return result;
        }

        private bool BeginCapture(string reason, out string message)
        {
            message = "已进入自由视角";
            if (_captured) return true;

            var window = _ownerWindow;
            UpdateHotkeyWindows();
            var rect = ViewportScreenRect();
            if (_disposed || _activeState != 0 || window == null ||
                !HasFreeLookForeground || rect == null || ShieldLocked || FreeRdpDisplayStalled)
            {
                message = "画面不在可用状态，无法进入自由视角";
                return false;
            }
            if (!IsRelativeInputReady || Input is not { } input)
            {
                message = "相对输入通道尚未连接，不能进入自由视角";
                return false;
            }

            if (!_nativeRelativeMouse)
            {
                InstallMouseHook();
                if (_mouseHook?.IsHooked != true)
                {
                    message = "无法捕获本机鼠标，已保留指针模式";
                    return false;
                }

                try
                {
                    _rawInput = RawMouseInput.TryCreate(window);
                    if (_rawInput != null)
                    {
                        _rawInput.Diagnostic = Debug;
                        _rawInput.WindowsRdpMotion = !UsesFreeRdp;
                        _rawInput.Moved = OnRawDelta;
                        _rawInput.AbsoluteMoved = (dx, dy) =>
                        {
                            // A remote mouse can deliver the same move through both the
                            // injected hook and WM_INPUT. ActiveX already owns its cursor.
                            if (Environment.TickCount64 >= Volatile.Read(ref _injectedMotionUntil))
                                OnRawDelta(dx, dy);
                        };
                        if (_rawInput.Start())
                            _lookQueue = new LookInputQueue(() => input, () => LookSensitivity, Debug, _previousLookCapture);
                    }
                }
                catch (Exception ex) { Debug("Raw Input 初始化失败：" + ex.Message); }

                if (_lookQueue == null)
                {
                    StopRawInput();
                    message = "无法读取鼠标的原始位移，已保留指针模式";
                    return false;
                }
            }

            Interlocked.Exchange(ref _movementWithoutRawInputSince, 0);
            _lastInputAt = DateTime.UtcNow;
            _captureInput = input;
            _softwareBatches = 0;
            Volatile.Write(ref _injectedMotionUntil, 0);
            _softwareMotion = !UsesFreeRdp && !_nativeRelativeMouse && input.Relay.SoftwareLookSupported
                ? new WindowsRdpLookMotion() : null;
            _captureConnectionGeneration = ConnectionGeneration;
            _captured = true;
            InputMode = ConsoleInputMode.FreeLook;
            RefreshFreeRdpInteractionProtection();
            StartLockWatchdog();
            EnsureToggleHotkey();
            PublishHookState();
            if (!_nativeRelativeMouse)
            {
                if (_hookState.Read() is not { Looking: true } initial || !CurrentGrant(initial))
                {
                    message = "画面接管状态变化，无法进入自由视角";
                    ReleaseCapture(message);
                    return false;
                }
                if (!UpdateCaptureClip(rect))
                {
                    message = "无法确认远程画面的鼠标范围，已退出自由视角";
                    ReleaseCapture(message);
                    return false;
                }
            }
            try { ShieldVisibleRequested?.Invoke(this, false); } catch { }
            InputModeChanged?.Invoke(this, InputMode);

            GiveKeyboardFocus();
            int request = FreeLookCaptureId;
            Dispatcher.InvokeAsync(() =>
            {
                if (_captured && request == FreeLookCaptureId && !_captureReleasePending &&
                    Volatile.Read(ref _releasePosted) == null && HasFreeLookForeground)
                {
                    GiveKeyboardFocus();
                    // Focus can move the process-wide mouse registration to the ActiveX control.
                    if (_captured && request == FreeLookCaptureId && !_captureReleasePending &&
                        _rawInput is { WindowsRdpMotion: true } raw && !raw.RefreshMotionReceiver())
                        DeferCaptureRelease("无法恢复 Windows RDP 的鼠标位移接收");
                }
            },
                System.Windows.Threading.DispatcherPriority.Input);

            Debug("进入自由视角（" + reason + "）焦点=" + (_ax?.ContainsFocus == true));
            return true;
        }

        /// <summary>
        /// 确保「锁定开关」热键已注册。
        /// 这个热键**常驻**（不只在锁定时），所以既能上锁也能解锁。
        /// </summary>
        private void EnsureToggleHotkey()
        {
            // ★ 幂等判断要看"已注册用的规格"是否等于当前想要的热键。
            //   原来只判断 _escapeHotkey != null 就返回，导致：
            //   · 第一次用默认 Ctrl+Alt+Q 注册成功
            //   · 用户改成 Ctrl+Alt+J 后，这里直接 return，新热键永远没注册
            //   现在：规格不一致就先释放再重注册；一致才跳过。
            if (_disposed || !IsVisible || _ownerWindow == null || !_ownerWindow.IsActive) return;
            if (!IsCurrentHotkeySurface || (_escapeHotkey != null && _hotkeySpec == ToggleHotkey && IsVisible)) return;

            var old = _escapeHotkey;
            _escapeHotkey = null;
            try { old?.Dispose(); } catch { }

            _hotkeySpec = ToggleHotkey;

            var spec = HotkeySpec.Parse(ToggleHotkey);
            if (spec == null || spec.Key == 0 && string.IsNullOrEmpty(spec.MouseButton))
            {
                Debug("热键配置无效：" + ToggleHotkey);
                return;
            }
            _escapeHotkey = NativeHotkey.RegisterForConsole(spec, () => OnToggleHotkey(null), this);
            SyncRelayHotkey("配置更新");

            if (_escapeHotkey == null)
                Debug("热键注册失败（可能被占用）：" + ToggleHotkey);
            else
                Debug("锁定热键已注册：" + ToggleHotkey);
        }

        private string _hotkeySpec = "";

        private void OnToggleHotkey(Func<bool>? stillOwnsShortcut)
        {
            if (!(stillOwnsShortcut?.Invoke() ?? CanUseToggleHotkey)) return;
            InputTrace.Write("LOCAL_HOTKEY", "实例=" + _inst + " 会话=" + CurrentSessionId
                + " _captured=" + _captured + " _activeState=" + _activeState
                + " HotkeyArmed=" + HotkeyArmed + " 调用方=" + InputTrace.Caller(3));
            Debug("执行热键切换 · guard=" + _hotkeyToggleVersion + " UI线程=" + Dispatcher.CheckAccess());
            // 只有空闲状态(0)才能进入；原实现把比较结果当成 -1 标记，导致所有事件直接返回。
            if (System.Threading.Interlocked.CompareExchange(ref _hotkeyToggleVersion, 1, 0) != 0) return;
            try { ToggleFromHotkey(stillOwnsShortcut); }
            finally { System.Threading.Interlocked.Exchange(ref _hotkeyToggleVersion, 0); }
        }

        private void ToggleFromHotkey(Func<bool>? stillOwnsShortcut)
        {
            var target = _captured ? ConsoleInputMode.Pointer : ConsoleInputMode.FreeLook;

            Debug("热键触发: target=" + target + " IsConnected=" + IsConnected + " _captured=" + _captured);

            // ★ 退出必须无条件放行。
            //   热键是脱离转视角状态的主要通道，任何前置条件（IsConnected / Input 就绪）
            //   一旦不成立就可能把用户卡在模式里 —— 所以退出分支放在最前面。
            if (target == ConsoleInputMode.Pointer)
            {
                SetInputMode(ConsoleInputMode.Pointer);
                return;
            }

            if (!IsConnected)
            {
                InputActivity?.Invoke(this, "画面尚未连接，无法进入自由视角");
                return;
            }
            SetInputMode(target, stillOwnsShortcut);
            Debug("热键切换结果 captured=" + _captured + " mode=" + InputMode);
        }

        private void ReleaseCapture(string reason, bool restoreShield = true)
        {
            _captureRequestId++;
            Volatile.Write(ref _releasePosted, null);
            bool wasCaptured = _captured;
            _captured = false;
            _captureInput = null;
            _captureReleasePending = false;
            Interlocked.Exchange(ref _movementWithoutRawInputSince, 0);
            InputMode = ConsoleInputMode.Pointer;
            StopLockWatchdog();
            ReleaseCursorClip();
            StopRawInput();
            StopLookInput();
            if (wasCaptured && !UsesFreeRdp)
                Volatile.Read(ref _hotkeyWindows)?.ReleaseLocalMouse();
            ReleasePointerCapture();
            PublishHookState();

            if (!wasCaptured) return;
            RefreshFreeRdpInteractionProtection();
            InputModeChanged?.Invoke(this, InputMode);
            if (restoreShield)
            {
                try { ShieldVisibleRequested?.Invoke(this, true); } catch { }
            }
            _keyboardFocusRetry = 20;
            ApplicationLog.Write("rdp-debug", $"退出自由视角 · 会话 {CurrentSessionId} · {reason}");
        }

        private void ReleaseCursorClip()
        {
            _clipWatch?.Dispose();
            _clipWatch = null;
            _captureClip = null;
            if (_clipOwner is { } owner) CursorClip.Clip.ReleaseOwned(owner);
            _clipOwner = null;
        }

        private void QueueCaptureClipRefresh()
        {
            if (!_captured || _nativeRelativeMouse || _captureReleasePending || _captureClipRefreshPending) return;
            _captureClipRefreshPending = true;
            Dispatcher.InvokeAsync(() =>
            {
                _captureClipRefreshPending = false;
                if (_captured && !_nativeRelativeMouse && !_captureReleasePending &&
                    !UpdateCaptureClip(ViewportScreenRect()))
                    DeferCaptureRelease("远程画面鼠标范围失效");
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private bool UpdateCaptureClip((int left, int top, int width, int height)? viewport)
        {
            if (viewport is { } r)
            {
                var clip = new System.Drawing.Rectangle(r.left, r.top, r.width, r.height);
                if (_captureReleasePending || Volatile.Read(ref _releasePosted) != null) return false;
                // No new clip without a live grant and a watchdog for this exact capture.
                if (_hookState.Read() is not { Looking: true } capture || !CurrentGrant(capture) ||
                    !capture.Windows.IsForeground()) return false;
                var owner = _clipOwner ??= new object();
                if (_captureClip.HasValue && !CursorClip.Clip.StillOwns(owner)) return false;
                if (CursorClip.Clip.Ensure(_captureClip, clip, false, out var applied, owner))
                {
                    _captureClip = applied;
                    _clipWatch ??= TickHub.RegisterBackground("RdpConsole.Pointer", 1, () =>
                    {
                        if (!ReferenceEquals(_clipOwner, owner)) return;
                        var failure = CheckCapture(out var grant);
                        if (failure == null && !CursorClip.Clip.StillOwns(owner))
                            failure = "系统光标限制已改变";
                        if (failure == null && grant is { Looking: true } &&
                            grant.Capture == capture.Capture && grant.Generation == capture.Generation) return;
                        if (!ReferenceEquals(_clipOwner, owner)) return;
                        CursorClip.Clip.ReleaseOwned(owner);
                        PostCaptureRelease(capture, $"前台输入授权失效 · 后台检查 · {failure ?? "接管已变化"}");
                    });
                    return true;
                }
            }
            ReleaseCursorClip();
            return false;
        }

        private void StopRawInput()
        {
            var rawInput = _rawInput;
            _rawInput = null;
            if (rawInput is { WindowsRdpMotion: true } && _lookQueue is { } queue)
            {
                var stats = queue.Statistics;
                ApplicationLog.Write("rdp-debug", $"Windows RDP 自由视角 · 会话 {CurrentSessionId} · " +
                    $"相对输入 {rawInput.RelativePackets} 绝对输入 {rawInput.AbsolutePackets} " +
                    $"模拟移动批次 {_softwareBatches} 代理支持 {_softwareMotion != null} " +
                    $"已写入位移 {stats.moves} 连续失败 {queue.ConsecutiveMoveFailures} 排队 {stats.queued}");
            }
            _softwareMotion = null;
            try { rawInput?.Dispose(); } catch { }
        }

        private void DeferCaptureRelease(string reason)
        {
            if (!_captured || _captureReleasePending) return;
            _captureReleasePending = true;
            _hookState.Publish(null);
            var currentQueue = _lookQueue;
            currentQueue?.Dispose();
            ReleaseCursorClip();
            Dispatcher.InvokeAsync(() =>
            {
                if (_captureReleasePending && ReferenceEquals(_lookQueue, currentQueue))
                    ReleaseCapture(reason);
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>
        /// 释放态光标出界检测（事件驱动，替代原 60ms 轮询定时器）。
        ///
        /// ★ 原来这里挂一个 60ms 的 DispatcherTimer，每 60ms 读一次
        ///   Cursor.Position + 算画布矩形，即使光标一动不动也在空转 ——
        ///   这正是「拖动/缩放窗口卡」的持续来源之一（多个 Console 各挂一个）。
        ///
        /// 现在改为**事件驱动**：只在全局鼠标钩子真的收到鼠标移动时，
        ///   用钩子自带的坐标（ev.X/ev.Y，就在 UI 线程）判断光标是否离开画布。
        ///   光标不动就零开销，离开画布的判定延迟从「最多 60ms」降到「下一次移动事件」。
        ///
        /// ★ 语义保持不变：释放态（_pointerCaptured 为真、且不在自由视角）
        ///   下光标移出画布 → 释放键鼠 + 请求外层重新上锁。
        /// </summary>
        private void WatchPointerCaptureEventDriven(int cursorX, int cursorY)
        {
            if (!CaptureOnClick || !_pointerCaptured || _captured || _activeState != 0) return;
            if (!IsConnected || !IsVisible) { ReleasePointerCapture(); return; }

            // ★ 画布矩形每 120ms 才重算一次：PointToScreen 有一定成本，
            //   而拖动窗口时移动事件每秒几十次，没必要每次都算。
            //   120ms 缓存下「出界」判定最多晚 120ms，人眼无感。
            var now = DateTime.UtcNow;
            var rect = _canvasRectCache;
            if (rect == null || now - _canvasRectCacheAt > CanvasRectTtl)
            {
                rect = CanvasScreenRectProvider?.Invoke() ?? ViewportScreenRect();
                _canvasRectCache = rect;
                _canvasRectCacheAt = now;
            }
            if (rect == null) { ReleasePointerCapture(); return; }

            bool inside = cursorX >= rect.Value.left && cursorX < rect.Value.left + rect.Value.width
                       && cursorY >= rect.Value.top && cursorY < rect.Value.top + rect.Value.height;
            if (inside) return;

            ReleasePointerCapture();
            try { ShieldRearmRequested?.Invoke(this); } catch { }
        }

        /// <summary>失焦/原生画面变化时完整撤销输入权限，必须重新点击才能恢复。</summary>
        public void ReleasePointerForRearm() => ReleasePointerForRearm("重新保护画面");

        internal void ReleasePointerForRearm(string reason)
        {
            Interlocked.Increment(ref _hotkeyContext);
            _pointerCaptured = false;
            PointerCaptureEnabled = false;
            if (!UsesFreeRdp) Volatile.Read(ref _hotkeyWindows)?.ReleaseLocalMouse();
            ReleaseCapture(reason, restoreShield: false);
            try { System.Windows.Input.Keyboard.ClearFocus(); } catch { }
        }

        private void ReleasePointerCapture()
        {
            if (!_pointerCaptured) return;
            _pointerCaptured = false;
            PointerCaptureEnabled = false;
            try { System.Windows.Input.Keyboard.ClearFocus(); } catch { }
            InputActivity?.Invoke(this, "键鼠已释放 · 点击画面可重新捕获");
        }

        /// <summary>自由视角将鼠标输入交给相对通道。指针模式使用原生 RDP 鼠标。</summary>
        private bool OnGlobalMouse(MouseHookEvent ev)
        {
            var failure = CheckCapture(out var state);
            if (failure != null || state == null)
            {
                if (state is { Looking: true } && Volatile.Read(ref _releasePosted) == null)
                    PostCaptureRelease(state, $"前台输入授权失效 · 鼠标监听 · {failure}");
                return false;
            }
            if (state.WatchPointer && ev.IsMove && Interlocked.Exchange(ref _watchPosted, 1) == 0)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                {
                    Interlocked.Exchange(ref _watchPosted, 0);
                    if (CurrentGrant(state) && GetCursorPos(out var pt)) WatchPointerCaptureEventDriven(pt.X, pt.Y);
                }));
            }
            if (!state.Looking || Volatile.Read(ref _releasePosted) != null) return false;
            if (_mouseCapture != state.Capture)
            {
                _mouseCapture = state.Capture;
                _injectedButtons.Clear();
                _passingMouseHotkey = null;
            }
            if (!ev.IsInjected && PassLocalMouseHotkey(ev, state)) return false;
            if (state.NativeRelative) return false;
            if (!state.RelayReady)
            {
                PostCaptureRelease(state, "相对输入通道断开");
                return false;
            }
            if (ev.IsInjected)
            {
                if (_injectedButtons.Count != 0) return true;
                // Leave the software cursor, its buttons and wheel on the original
                // ActiveX route. Only supplement movement while the game hides its cursor.
                if (ev.IsMove)
                {
                    long now = Environment.TickCount64;
                    Volatile.Write(ref _injectedMotionUntil, now + WindowsRdpLookMotion.RawPriorityMs);
                    if (state.Software is { } motion && motion.Move(ev.X, ev.Y, now))
                        _ = FlushSoftwareMotionAsync(state, motion);
                }
                Interlocked.Exchange(ref _movementWithoutRawInputSince, 0);
                return false;
            }
            if (ev.IsMove)
            {
                Volatile.Write(ref _injectedMotionUntil, 0);
                // WM_INPUT delivers movement separately and clears this timestamp.
                long now = Environment.TickCount64;
                long since = Volatile.Read(ref _movementWithoutRawInputSince);
                if (since == 0 || now - _lastUnmatchedMoveAt > RawInputMovementGapMs)
                    Interlocked.Exchange(ref _movementWithoutRawInputSince, since = now);
                _lastUnmatchedMoveAt = now;
                if (now - since < RawInputLossTimeoutMs) return true;
                PostCaptureRelease(state, "设备未提供原始鼠标位移");
                return false;
            }

            bool down = ev.IsLeftDown || ev.IsRightDown || ev.IsMiddleDown;
            bool up = ev.IsLeftUp || ev.IsRightUp || ev.IsMiddleUp;
            if (!(down || up || ev.IsWheel)) return false;
            // The hook reuses ev. Copy the edge, never retain ev in a dispatcher operation.
            string? button = ev.IsWheel ? null : ButtonNameOf(ev);
            int delta = ev.WheelDelta;
            if (up ? !_injectedButtons.Remove(button!) : !state.Windows.HitTest(ev.X, ev.Y)) return false;
            if (down) _injectedButtons.Add(button!);
            long posted = Environment.TickCount64;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (!_captured || FreeLookCaptureId != state.Capture || ConnectionGeneration != state.Generation) return;
                if (_captureReleasePending || Volatile.Read(ref _releasePosted) != null) return;
                var rejected = InvalidGrant(state);
                if (rejected == null && (!OwnsForegroundFreeLook || !state.Windows.IsForeground()))
                    rejected = "前台窗口变化";
                if (rejected == null && (!ReferenceEquals(Input, _captureInput) || _lookQueue == null || !IsRelativeInputReady))
                    rejected = "相对输入通道断开";
                if (rejected == null && Environment.TickCount64 - posted > InputSnapshot<HookState>.ExpiryMs)
                    rejected = "鼠标输入已过期";
                if (rejected == null && !_hookState.Touch(state)) rejected = "授权过期或已切换";
                if (rejected != null || _lookQueue == null)
                {
                    DeferCaptureRelease(rejected ?? "相对输入通道断开");
                    return;
                }
                _lastInputAt = DateTime.UtcNow;
                if (button != null) _lookQueue.EnqueueButton(button, down);
                else _lookQueue.EnqueueWheel(delta);
            }));
            return true;
        }

        private async Task FlushSoftwareMotionAsync(HookState state, WindowsRdpLookMotion motion)
        {
            // Let a matching raw packet win before sending any supplemental movement.
            await Task.Delay(WindowsRdpLookMotion.BatchMs).ConfigureAwait(false);
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                var (dx, dy) = motion.Take(Environment.TickCount64);
                if ((dx == 0 && dy == 0) || !ReferenceEquals(_hookState.Read(), state) ||
                    !CurrentGrant(state) || !OwnsForegroundFreeLook || _captureReleasePending ||
                    Volatile.Read(ref _releasePosted) != null || state.Windows.WindowsInputLoss() != null ||
                    !ReferenceEquals(Input, _captureInput) || !IsRelativeInputReady || _lookQueue == null ||
                    !_hookState.Touch(state)) return;
                _lastInputAt = DateTime.UtcNow;
                _softwareBatches++;
                _lookQueue.EnqueueSoftwareMove(dx, dy);
            }));
        }

        // Only pair the two reports of a side-button press. Two presses from the same
        // input source remain independent, including rapid double clicks.
        private readonly long[] _lastSidePress = new long[2];
        private readonly long[] _sideActionUntil = new long[2];
        internal volatile bool RawSideInputAttached;
        private bool IsSidePressEcho(HotkeySpec spec)
            => RawSideInputAttached && spec.MouseButton is "X1" or "X2"
               && Volatile.Read(ref _sideActionUntil[spec.MouseButton == "X1" ? 0 : 1]) > Environment.TickCount64;
        internal bool ClaimSidePress(string button, bool raw, uint time)
        {
            int index = button == "X1" ? 0 : 1;
            Volatile.Write(ref _sideActionUntil[index], Environment.TickCount64 + 400);
            // Upper bits encode present + source. Raw Input and LL now race on different threads.
            const long seen = 1L << 33, source = 1L << 32;
            while (true)
            {
                long prior = Volatile.Read(ref _lastSidePress[index]);
                int delta = unchecked((int)(time - (uint)prior));
                bool echo = (prior & seen) != 0 && ((prior & source) != 0) != raw && delta is >= -8 and <= 8;
                long next = echo ? 0 : seen | (raw ? source : 0) | time;
                if (Interlocked.CompareExchange(ref _lastSidePress[index], next, prior) == prior) return !echo;
            }
        }

        internal bool HandleRawLookButton(string button)
        {
            if (!CanUseMouseToggleHotkey()) return false;
            var spec = HotkeySpec.Parse(ToggleHotkey);
            if (!(spec?.MouseButton == button && spec.ModifiersMatch()) && !(_captured && button == "X1"))
                return false;
            if (!ClaimSidePress(button, true, RawMouseInput.MessageTime)) return true;
            int context = HotkeyContext, generation = ConnectionGeneration;
            bool captured = _captured;
            Volatile.Write(ref _localHotkeyHandledAt, Environment.TickCount64);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                OnToggleHotkey(() => RawSideInputAttached && context == HotkeyContext &&
                    generation == ConnectionGeneration && captured == _captured && CanUseMouseToggleHotkey())));
            return true;
        }

        private HotkeySpec? _passingMouseHotkey;

        // 自由视角钩子先于 RDP 收到鼠标键。放行配对事件，Relay 回传由本机命中时间去重。
        private bool PassLocalMouseHotkey(MouseHookEvent ev, HookState state)
        {
            if (_passingMouseHotkey?.MatchesMouseRelease(ev) == true)
            {
                _passingMouseHotkey = null;
                return true;
            }
            if (_passingMouseHotkey?.MatchesMouse(ev) == true) return true;

            if (!(ev.IsLeftDown || ev.IsRightDown || ev.IsMiddleDown
                  || ev.IsXButton1Down || ev.IsXButton2Down)) return false;
            var spec = state.Toggle;
            if (spec?.MatchesMouse(ev) != true || !spec.ModifiersMatch())
                spec = ev.IsXButton1Down ? EmergencyMouseHotkey : null;
            if (spec == null || !CanReceiveHook((ev.X, ev.Y))) return false;

            _passingMouseHotkey = spec;
            if (RawSideInputAttached && spec.MouseButton is "X1" or "X2"
                && !ClaimSidePress(spec.MouseButton, false, ev.Timestamp)) return true;
            Volatile.Write(ref _localHotkeyHandledAt, Environment.TickCount64);
            long posted = Environment.TickCount64;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (_captured && Environment.TickCount64 - posted <= InputSnapshot<HookState>.ExpiryMs &&
                    CurrentGrant(state) && _hookState.Read() != null && CanUseMouseToggleHotkey())
                    SetInputMode(ConsoleInputMode.Pointer);
            }));
            return true;
        }

        private static readonly HotkeySpec EmergencyMouseHotkey = new() { MouseButton = "X1" };

        private async Task InjectClickAsync(double uiX, double uiY, string button = "left")
        {
            var input = Input;
            if (input == null) return;
            try
            {
                var (rx, ry) = input.Mapper.ToRemote(uiX, uiY);
                Debug("注入点击 UI(" + (int)uiX + "," + (int)uiY + ") → 远端(" + rx + "," + ry + ") " + button);
                await input.ClickUiAsync(uiX, uiY, button).ConfigureAwait(false);

                // 点完立刻回读远端光标，确认真的落在那
                var after = await input.Relay.CursorAsync().ConfigureAwait(false);
                if (after != null)
                    Debug("  远端光标实际 = " + after.X + "," + after.Y);
            }
            catch (Exception ex) { Debug("注入点击失败：" + ex.Message); }
        }

        /// <summary>把钩子事件映射成注入通道认识的按钮名。</summary>
        private static string ButtonNameOf(MouseHookEvent ev)
        {
            if (ev.IsRightDown || ev.IsRightUp) return "right";
            if (ev.IsMiddleDown || ev.IsMiddleUp) return "middle";
            return "left";
        }

        /// <summary>页面重新显示时调用：重新确认可见性并补装钩子。</summary>
        public void OnShown()
        {
            if (_freeRdp is { } client)
            {
                AttachOwnerWindow();
                UpdateHotkeyWindows();
                InstallMouseHook();
                EnsureToggleHotkey();
                client.NotifyViewportShown();
                return;
            }
            try
            {
                AttachOwnerWindow();
                InstallMouseHook();
                EnsureToggleHotkey();
                RefreshViewport();
                GiveKeyboardFocus();
            }
            catch { }
        }

        /// <summary>
        /// 把键盘焦点交给 RDP 控件。
        ///
        /// ★ 只调 AxHost.Focus() 是不够的（实测）：
        ///   Win32 层面焦点会落在 WPF 的 IHWindowClass（Input Capture Window）上，
        ///   按键被 WPF 截走后不会转给 RDP 控件，游戏里按 ESC 就没反应。
        ///
        /// 正确做法：
        ///   1. 让 WPF 别插手键盘（KeyboardNavigation 关掉、不设 Focusable）
        ///   2. 直接对 OCX 的 HWND 调原生 SetFocus
        /// </summary>
        public void GiveKeyboardFocus()
        {
            if (UsesFreeRdp)
            {
                if (!CaptureOnClick || _pointerCaptured || _captured) ForceKeyboardFocus();
                return;
            }
            try
            {
                if (CaptureOnClick && !_pointerCaptured && !_captured) return;
                if (!IsVisible || _ax == null || !_ax.IsHandleCreated) return;
                UpdateHotkeyWindows();
                if (!OwnsForegroundWindow) return;

                _host.Focusable = false;

                var form = System.Windows.Forms.Control.FromChildHandle(_ax.Handle);
                IntPtr target = _ax.ContainsFocus
                    ? _ax.Handle
                    : (form?.Handle ?? _ax.Handle);

                // 先进 WinForms 层拿焦点，再对 OCX 句柄原生 SetFocus
                _ax.Focus();
                SetFocus(target);

                Debug("键盘焦点 -> RDP 控件 (ax.ContainsFocus=" + _ax.ContainsFocus
                      + " hwnd=" + target + ")");
            }
            catch (Exception ex) { Debug("设置键盘焦点失败：" + ex.Message); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool UpdateWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        private const int SwHide = 0;
        private const int SwShowNoActivate = 4;
        private const uint RdwInvalidate = 0x0001;
        private const uint RdwErase = 0x0004;
        private const uint RdwAllChildren = 0x0080;
        private const uint RdwUpdateNow = 0x0100;

        private const uint SwpNosize = 0x0001;
        private const uint SwpNomove = 0x0002;
        private const uint SwpNozorder = 0x0004;
        private const uint SwpNoactivate = 0x0010;
        /// <summary>藏到屏幕外的坐标（远在虚拟屏左边，用户绝对看不到）。</summary>
        private const int ParkX = -32000;
        private const int ParkY = -32000;

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool ScreenToClient(IntPtr hWnd, ref ScreenPoint point);

        /// <summary>
        /// 显式显示/隐藏 RDP 的原生窗口。
        ///
        /// ★ 为什么必须这么做（实测过的真实故障）：
        ///   RdpConsole 内部是 WindowsFormsHost → 独立 HWND，
        ///   WPF 的 Visibility.Collapsed **不会**隐藏它的原生子窗口。
        ///   主窗口切到启动台/设置时只改页面 Visibility，RDP 会继续浮在最上层，
        ///   盖住左侧导航和其它页面内容。
        ///
        /// ★ 为什么不"把控件摘出视觉树"：
        ///   那会让 ActiveX 在容器之间反复进出，正是 0x119 事故的高风险形态。
        ///   这里只动原生窗口的显示状态，控件树结构完全不变。
        /// </summary>
        /// <summary>
        /// 上次设置的可见状态。null = 还没设置过。
        /// ★ 用于幂等：状态没变就**不要**再动窗口。
        /// </summary>
        private bool? _nativeVisibleState;
        private IntPtr _nativeVisibilityHandle;

        public void SetNativeVisible(bool visible)
        {
            if (_disposed) return;

            // ★★ 幂等短路（2.17.3 修）。★★
            //
            //   用户实测：「中控页面 RDP 画面之间切换也会晃动一下，配置菜单切 RDP 也会缩放一下」。
            //
            //   根因就在这里：SyncNativeVisibility 每次切页会对**所有**画面无差别调用本方法，
            //   于是本来就在原位、正显示着的画面也会被「移到屏幕外(-32000) → 再移回」，
            //   而移回要调 RestoreHostToLayout()，它内部强制 UpdateLayout() 同步重排整棵树。
            //   几何最终不变（实测切页前后窗口/内容区尺寸完全一致），但中间有瞬移+重排+重绘，
            //   视觉上就是「按左上角缩放了一下」。
            //
            //   同一 HWND 已应用此状态时，跳过移动和布局。
            if (_nativeVisibleState != visible)
            {
                _nativeVisibleState = visible;
                SyncFreeRdpFrameWatch();
                _nativeVisibilityHandle = IntPtr.Zero;
                Interlocked.Increment(ref _hotkeyContext);
                RefreshFreeRdpInteractionProtection();
            }

            // ★ 不再用 SW_HIDE 来"藏"RDP 窗口。
            //
            //   实测结论：SW_HIDE 会让 RDP 丢弃绘制表面，之后 SW_SHOW 回来是纯黑，
            //   只有远端产生新画面才恢复（InvalidateRect / RedrawWindow 都救不回来）。
            //
            //   改用「移到屏幕外」：窗口始终处于显示状态，绘制表面一直活着，
            //   移回来立刻就是正确画面。视觉上与隐藏完全一样（用户看不到）。
            try
            {
                var hostHwnd = _host?.Handle ?? IntPtr.Zero;
                if (hostHwnd == IntPtr.Zero || _nativeVisibilityHandle == hostHwnd) return;

                // 恢复窗口可能同步触发布局。先缓存 HWND 防止重入，失败时允许重试。
                _nativeVisibilityHandle = hostHwnd;
                bool moved = visible
                    ? RestoreHostToLayout(hostHwnd)
                    : SetWindowPos(hostHwnd, IntPtr.Zero, ParkX, ParkY, 0, 0,
                        SwpNosize | SwpNozorder | SwpNoactivate);
                if (_nativeVisibleState != visible || _nativeVisibilityHandle != hostHwnd) return;
                if (!moved)
                {
                    _nativeVisibilityHandle = IntPtr.Zero;
                    return;
                }
            }
            catch
            {
                _nativeVisibilityHandle = IntPtr.Zero;
                return;
            }

            if (visible)
            {
                _host.UpdateViewportClip();
                // 移回来之后刷新一次，确保立刻呈现而不是等下一次远端更新。
                try { RefreshViewport(); } catch { }
            }

            Debug("RDP 原生窗口 " + (visible ? "移回原位" : "移到屏幕外"));
        }

        /// <summary>
        /// 把宿主窗口放回 WPF 为它安排的位置。
        ///
        /// 做法：先让 WPF 失效布局（宿主被移到屏幕外后，WPF 并不知道位置变了），
        /// 再读宿主相对屏幕的真实位置，用 SetWindowPos 显式纠正。
        /// 这样即使 WPF 之后自己重排，也不会把窗口留在屏幕外。
        /// </summary>
        private bool RestoreHostToLayout(IntPtr hostHwnd)
        {
            try
            {
                // ★★ 不要在这里无条件 InvalidateMeasure/Arrange + UpdateLayout。★★
                //
                //   用户实测（精确复现序列）：
                //     「配置切 A 不晃 / 切配置切 A 不晃 / 切配置切 B 晃 / 再切配置切 B 不晃 / 切配置切 A 晃」
                //   —— 即「某画面第一次从隐藏恢复成可见」时才晃，同一画面再次恢复就不晃。
                //
                //   原因就在这里：WPF 布局槽位从来没变过，变的只是原生 HWND 的屏幕坐标
                //   （被 SetWindowPos 移到了屏幕外的 ParkX/ParkY）。
                //   PointToScreen 返回的是 WPF 的布局坐标，与原生窗口当前在哪无关，
                //   所以**不需要**先失效布局就能读到正确位置。
                //
                //   无条件 UpdateLayout() 会在窗口"正要显示"的这一拍强制重排整棵可视化树，
                //   视觉上就是画面抖一下。第一次恢复时布局可能真的还没跑过（IsArrangeValid=false），
                //   所以只在确实需要时才补一次 —— 需要时也只影响这一个宿主。
                bool needLayout = false;
                try
                {
                    needLayout = !_host.IsMeasureValid || !_host.IsArrangeValid;
                }
                catch { needLayout = true; }

                if (needLayout)
                {
                    try { _host.InvalidateMeasure(); } catch { }
                    try { _host.InvalidateArrange(); } catch { }
                    try { UpdateLayout(); } catch { }
                }

                if (_nativeVisibleState != true || !_host.IsVisible || _host.ActualWidth <= 0 || _host.ActualHeight <= 0)
                    return false;
                var screen = _host.PointToScreen(new Point(0, 0));
                var position = new ScreenPoint { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };

                // SetWindowPos 对子 HWND 使用父窗口客户区坐标。
                var parent = GetParent(hostHwnd);
                if (parent == IntPtr.Zero || !ScreenToClient(parent, ref position)) return false;
                return SetWindowPos(hostHwnd, IntPtr.Zero, position.X, position.Y, 0, 0,
                    SwpNosize | SwpNozorder | SwpNoactivate);
            }
            catch (Exception ex)
            {
                Debug("恢复宿主窗口位置失败：" + ex.Message);
                return false;
            }
        }

        private bool SetNativeRelativeMouse(bool enabled)
        {
            if (_ocx == null) return false;
            try
            {
                dynamic settings = _ocx.AdvancedSettings6;
                settings.RelativeMouseMode = enabled;
                bool actual = settings.RelativeMouseMode;
                _nativeRelativeMouse = actual;
                Debug("RDP 原生相对鼠标模式=" + actual + " requested=" + enabled
                    + " connected=" + IsConnected);
                return actual == enabled;
            }
            catch (Exception ex)
            {
                _nativeRelativeMouse = false;
                Debug("设置 RDP 原生相对鼠标失败：" + ex.Message);
                return false;
            }
        }

        public bool IsLooking => _captured;
        private bool IsRelativeInputReady => UsesLocalSession(Account) && Input?.Relay.IsConnected == true && _inputUsable;

        private int _hotkeyConfigVersion;

        internal event Action<RdpConsole, bool, bool>? RelayFullScreenHotkey;

        internal async void SyncRelayHotkey(string reason)
        {
            var input = Input;
            if (input == null || !input.Relay.IsConnected) return;
            int version = System.Threading.Interlocked.Increment(ref _hotkeyConfigVersion);
            string label = ToggleHotkey;
            var settings = App.Config.Settings;
            string fullScreen = HotkeySpec.ParseRdpHotkey(settings.FullScreenHotkey, "F11")?.ToString() ?? "";
            string exitFullScreen = HotkeySpec.ParseRdpHotkey(settings.ExitFullScreenHotkey)?.ToString() ?? "";
            if (string.Equals(fullScreen, exitFullScreen, StringComparison.OrdinalIgnoreCase))
                exitFullScreen = "";
            try
            {
                // 热键配置不需要 trace；避免每个按键都同步写目标用户日志。
                var response = await input.Relay.ConfigureHotkeyAsync(label, fullScreen, exitFullScreen);
                if (version != _hotkeyConfigVersion || !ReferenceEquals(Input, input)) return;
                Debug("目标热键配置(" + reason + ")=" + (response?.Message ?? "无响应") + " · " + ToggleHotkey);
                if (response?.Ok != true)
                    InputActivity?.Invoke(this, "目标热键接收器未就绪，可暂时使用工具栏切换");
            }
            catch (Exception ex) { Debug("目标热键配置异常：" + ex.Message); }
        }

        /// <summary>本机刚处理过热键的时间点，用于让目标会话忽略同一次按键。</summary>
        private long _localHotkeyHandledAt = long.MinValue;

        private void OnRelayHotkey(SessionInput input, string key)
        {
            if (NativeHotkey.HotkeysSuppressed || !_uiVisibleCache
                || !IsCurrentHotkeySurface || _hostDisabled || !ReferenceEquals(Input, input)) return;

            if (key is "fullscreen" or "fullscreen-exit")
            {
                QueueRelayFullScreenHotkey(input, key == "fullscreen-exit");
                return;
            }
            if (key != "toggle") return;

            // 管道线程只读快照和 Win32 状态。收到通知时，输入必须已经属于这个画面。
            int context = HotkeyContext;
            int generation = ConnectionGeneration;
            bool looking = Volatile.Read(ref _captured);
            var spec = HotkeySpec.Parse(ToggleHotkey);
            var windows = Volatile.Read(ref _hotkeyWindows);
            if (spec == null || windows == null) return;
            if (IsSidePressEcho(spec)) return;
            if (spec.IsMouse && IsLocalHotkeyEcho()) return;

            bool overSurface = spec.IsMouse
                ? GetCursorPos(out var point) && windows.HitTest(point.X, point.Y)
                : windows.HasFocus(requireKeyboardFocus: true);
            if (!overSurface) return;

            bool OwnsShortcut()
            {
                if (context != HotkeyContext || generation != ConnectionGeneration
                    || !ReferenceEquals(Input, input) || !input.Relay.IsConnected || looking != _captured) return false;
                if (!spec.IsMouse) return CanUseToggleHotkey;
                return !IsLocalHotkeyEcho() && CanUseMouseToggleHotkey();
            }

            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
                new Action(() => OnToggleHotkey(OwnsShortcut)));
        }

        private void QueueRelayFullScreenHotkey(SessionInput input, bool exitOnly)
        {
            var settings = App.Config.Settings;
            var spec = exitOnly ? HotkeySpec.ParseRdpHotkey(settings.ExitFullScreenHotkey)
                : HotkeySpec.ParseRdpHotkey(settings.FullScreenHotkey, "F11");
            if (spec == null || IsSidePressEcho(spec)) return;
            int context = HotkeyContext;
            int generation = ConnectionGeneration;
            int configVersion = Volatile.Read(ref _hotkeyConfigVersion);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (configVersion != _hotkeyConfigVersion || context != HotkeyContext
                    || generation != ConnectionGeneration || !ReferenceEquals(Input, input)
                    || !input.Relay.IsConnected) return;
                if (!IsSidePressEcho(spec)) RelayFullScreenHotkey?.Invoke(this, spec.IsMouse, exitOnly);
            }));
        }

        private bool IsLocalHotkeyEcho() => Volatile.Read(ref _localHotkeyHandledAt) >= Environment.TickCount64 - 400;

        private void SetStatus(string text)
        {
            try { Dispatcher.InvokeAsync(() => StatusChanged?.Invoke(this, text)); } catch { }
        }

        /// <summary>把连接过程的细节落到 %LOCALAPPDATA%\SoulLink\rdp-debug.log，方便排查。</summary>
        /// <summary>
        /// 运行日志（正常状态**不落盘**）。
        ///
        /// ★ 长期挂机不能把每秒的正常状态都写进文件：
        ///   原来每次热键注册、钩子安装、焦点切换、监控 tick 都写一行，
        ///   实测 1 小时 4593 行（442KB），一年可达数 GB。
        ///
        /// 现在只记录真正有价值的内容：
        ///   · 异常 / 失败 / 拒绝 / 超时 / 跳过（含"失败""异常""拒绝""超时""错误"等字样）
        ///   · 关键状态跃迁（连接成功、投送成功、进入/退出自由视角）
        /// 其余一律丢弃。
        ///
        /// 需要完整调试时，命令行加 --verbose-log 即可恢复全量。
        /// </summary>
        internal static void Debug(string message)
        {
            if (message == null) return;
            try
            {
                if (!VerboseLog && !IsImportant(message)) return;
                ApplicationLog.Write("rdp-debug", message);
            }
            catch { }
        }

        /// <summary>是否记录全量日志（--verbose-log 或环境变量 SOULLINK_VERBOSE_LOG=1）。</summary>
        internal static bool VerboseLog { get; } = DetectVerbose();

        private static bool DetectVerbose()
        {
            try
            {
                foreach (var a in Environment.GetCommandLineArgs())
                    if (a != null && a.Equals("--verbose-log", StringComparison.OrdinalIgnoreCase)) return true;
                string? env = Environment.GetEnvironmentVariable("SOULLINK_VERBOSE_LOG");
                return env == "1";
            }
            catch { return false; }
        }

        /// <summary>判断一条日志是否值得落盘（异常/关键跃迁）。</summary>
        private static bool IsImportant(string m)
        {
            // ① 异常类关键词
            if (m.Contains("失败") || m.Contains("异常") || m.Contains("拒绝")
                || m.Contains("超时") || m.Contains("错误") || m.Contains("不可用")
                || m.Contains("跳过") || m.Contains("警告") || m.Contains("不匹配")
                || m.Contains("无响应") || m.Contains("未就绪"))
                return true;

            // ② 关键状态跃迁
            if (m.Contains("注入代理已投送") || m.Contains("注入代理已连接")
                || m.Contains("进入自由视角") || m.Contains("退出自由视角")
                || m.Contains("真实会话号") || m.Contains("通道投送成功")
                || m.Contains("已连上") || m.Contains("连接成功"))
                return true;

            // ③ 其余（焦点切换、钩子安装、热键注册、监控 tick、边框色…）丢弃
            return false;
        }

        /// <summary>创建 OCX（幂等）。</summary>
        private void EnsureHost()
        {
            if (_ax != null)
            {
                if (!ReferenceEquals(_host.Child, _ax))
                {
                    MountHostForCreation();
                    _host.Child = _ax;
                }
                return;
            }

            Exception? last = null;
            var failures = new List<string>();
            foreach (var clsid in CandidateClsids)
            {
                RdpAxHost? ax = null;
                try
                {
                    ax = new RdpAxHost(clsid);
                    // ★ 点击瞬间就广播"我被点了"，外层据此当拍切焦点。
                    //   解锁态下 RDP 会吞掉鼠标消息，只靠看门狗轮询会慢半拍
                    //   （用户实测：第一下点击不切焦点）。
                    ax.MouseActivated += OnAxMouseActivated;

                    // ★★ 顺序不能改：先"挂进视觉树 + 可见"，再创建 OCX。★★
                    //
                    //   RdpAxHost.EnsureCreated() 内部是 Control.CreateControl()，
                    //   而 WinForms 的 CreateControl() 在控件**不可见**时是空操作：
                    //   宿主 WindowsFormsHost 保持 Visibility=Collapsed 且没有父窗口
                    //   时，AxHost 的窗口根本不会被创建，AttachInterfaces 也不会被
                    //   调用 → GetOcx() 恒为 null → 每个候选都"创建后 OCX 为空"，
                    //   最终报"无法创建 RDP 控件"（2.17.17 回归，2026-11-20 实测）。
                    //
                    //   本机 .NET 8 实测对照（同一台机器、同一 CLSID）：
                    //     · host 分离 + Collapsed → OCX 为空，且**不抛任何异常**
                    //     · host 分离 + Visible   → OCX 正常
                    //     · host 已挂 + Collapsed → OCX 正常（要求外层已在窗口里）
                    //   失败时下方会把宿主收回，未连接的 Console 依然不会在窗口上
                    //   露出方形 HWND（见构造函数里关于 DWM 圆角的说明）。
                    MountHostForCreation();
                    _host.Child = ax;

                    ax.EnsureCreated();
                    if (ax.Ocx == null)
                    {
                        failures.Add(clsid + "：控件创建后 OCX 为空（控件未创建，宿主不可见或 COM 未激活）");
                        DetachControl(ax);
                        continue;
                    }

                    _ax = ax;
                    _ocx = ax.Ocx;
                    AttachExperimentalRdp();
                    UpdateFileDropRegistration();
                    UpdateHotkeyWindows();
                    LogBus.Info("RDP 控件就绪", "CLSID " + clsid);
                    return;
                }
                catch (Exception ex)
                {
                    failures.Add(clsid + "：" + ex.GetType().Name
                                 + " 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
                    last = ex;
                    DetachControl(ax);
                }
            }

            // ★ 全部候选都失败：把宿主收回（保持未挂载、不可见）。
            //   未连接的 Console 不该在窗口上留下一块方形 HWND。
            UnmountHostAfterFailure();

            // ★ 每个候选的失败原因都要带出来：
            //   原来只保留最后一条，v9/v10 的真实 HRESULT 被 v11 的
            //   "OCX 为空"覆盖，排查时完全看不出是"没注册类"还是"不可见"。
            throw new InvalidOperationException(
                "无法创建 RDP 控件。系统可能缺少远程桌面 ActiveX 组件。\n"
                + string.Join("\n", failures), last);
        }

        /// <summary>
        /// 创建 OCX 前把宿主挂进视觉树并置为可见 —— 这是 CreateControl() 真正创建
        /// ActiveX 窗口的前提条件（见 EnsureHost 里的实测说明）。
        /// </summary>
        private void MountHostForCreation(bool updateLayout = true)
        {
            try
            {
                if (!Children.Contains(_host)) Children.Add(_host);
                if (_host.Visibility != Visibility.Visible) _host.Visibility = Visibility.Visible;
                if (updateLayout) _host.UpdateLayout();
            }
            catch { }
        }

        /// <summary>放弃这个候选控件：摘掉并释放，避免残留半成品 HWND / RCW。</summary>
        private void DetachControl(RdpAxHost? ax)
        {
            if (ax == null) return;
            try { if (ReferenceEquals(_host.Child, ax)) _host.Child = null; } catch { }
            try { ax.MouseActivated -= OnAxMouseActivated; } catch { }
            try { ax.Dispose(); } catch { }
        }

        /// <summary>创建失败后恢复"未挂载、不可见"状态，保住 DWM 圆角。</summary>
        private void UnmountHostAfterFailure()
        {
            try
            {
                _host.Child = null;
                if (Children.Contains(_host)) Children.Remove(_host);
                _host.Visibility = Visibility.Collapsed;
            }
            catch { }
        }

        /// <summary>
        /// 连接到指定账号的会话。会按设置决定是否先 tsdiscon。
        /// </summary>
        public Task<(bool ok, string message)> ConnectAsync(Account account, AppSettings settings, int sessionId)
            => ConnectAsync(account, settings, sessionId, null, null);

        internal bool MatchesConnectedTarget(Account account) => IsConnected && _connectedTarget == ModuleMessaging.RdpTarget.From(account);

        internal async Task<(bool ok, string message)> ConnectAsync(Account account, AppSettings settings, int sessionId,
            Func<bool>? authorize, RdpSessionOperation.Session? expectedSession)
        {
            if(!RdpBackendPolicy.UsesLegacy(account))return (false,RdpBackendPolicy.ManualRequired);
            if (IsRdpConnecting) return (false, "画面正在连接，请稍候。");
            var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _connectionAttempt = attempt;
            _connectingFreeRdp = account.RdpBackend == RdpClientBackend.FreeRdp;
            try { return await ConnectCoreAsync(account, settings, sessionId, authorize, expectedSession); }
            finally
            {
                _connectingFreeRdp = false;
                _connectionAttempt = null;
                attempt.TrySetResult();
            }
        }

        internal async Task DisconnectForReconnectAsync()
        {
            var pending = _connectingFreeRdp ? _connectionAttempt?.Task : null;
            Disconnect();
            if (pending != null) await pending;
        }

        private async Task<(bool ok, string message)> ConnectCoreAsync(Account account, AppSettings settings, int sessionId,
            Func<bool>? authorize, RdpSessionOperation.Session? expectedSession,
            CancellationToken reconnectToken = default)
        {
            if (AccountScope.IsPrimaryUser(account)) return (false, "主会话无需连接 RDP。");
            if(!RdpBackendPolicy.UsesLegacy(account))return (false,RdpBackendPolicy.ManualRequired);
            if (_disposed || !RdpSessionOperation.IsAuthorized(authorize)) return (false, "会话授权已变更或画面已关闭。");
            var requestedTarget = ModuleMessaging.RdpTarget.From(account);
            var reconnectLogin = reconnectToken.CanBeCanceled ? expectedSession : null;
            int generation = ConnectionGeneration;
            if (UsesFreeRdp)
                return reconnectLogin == null && MatchesConnectedTarget(account) && account.RdpBackend == RdpClientBackend.FreeRdp
                    ? (true, "FreeRDP 已连接。") : (false, "请先重新连接画面。");
            await _freeRdpClose;
            if (!await WaitForNativeDisconnectAsync(authorize))
                return (false, "旧 Windows RDP 画面尚未断开，请稍后重试。");
            if (_disposed || !RdpSessionOperation.IsAuthorized(authorize) || ModuleMessaging.RdpTarget.From(account) != requestedTarget)
                return (false, "会话授权或连接配置已变更。");

            int? nativeState = ReadNativeConnectionState();
            if (account.RdpBackend == RdpClientBackend.FreeRdp)
            {
                if (generation != ConnectionGeneration) return (false, "FreeRDP 连接已取消。");
                if (nativeState != 0)
                    return (false, "请先重新连接画面以切换到 FreeRDP。");
                if (!FreeRdpEligibleFor(account))
                    return (false, "FreeRDP 需要同机 Windows 会话，且 RDP 登录用户与所选账号一致。请检查用户配置，或选择 Windows RDP。");
                if (ExperimentalModule.RenderFeature == null)
                    return (false, ExperimentalModule.FreeRdpUnavailableReason);
                return await ConnectFreeRdpAsync(account, settings, sessionId, requestedTarget, authorize, expectedSession,
                    reconnectToken);
            }
            if (nativeState != 0 && nativeState != 1)
                return (false, "Windows RDP 控件正在切换连接状态，请稍候。");

            bool lanAgent = AccountScope.IsLanAgentPaired(account);
            string configuredHost = account.RdpHost?.Trim() ?? "";
            bool localSession = RdpSessionOperation.UsesLocalSession(configuredHost, lanAgent);
            bool ConfigurationMatches() => account.RdpBackend==RdpClientBackend.Windows &&
                ModuleMessaging.RdpTarget.From(account) == requestedTarget &&
                AccountScope.IsLanAgentPaired(account) == lanAgent;
            if (lanAgent && RdpSessionOperation.IsLocalHost(configuredHost))
            {
                const string message = "请填写目标电脑的 RDP 地址。";
                SetStatus(message);
                return (false, message);
            }

            // 已经连着就别再连：同一会话的第二个客户端会把第一个踢下线
            if (HasNativeConnection)
            {
                if (reconnectLogin != null)
                    return (false, "Windows RDP 控件已恢复连接，未重新拨号。请确认原画面。");
                if (_lanConnection != lanAgent || _localSessionConnection != localSession || _connectedTarget != requestedTarget)
                    return (false, "当前画面仍使用旧的连接配置，请先手动重新连接。");
                Debug("已有连接，跳过重复 ConnectAsync");
                return (true, "已连接");
            }

            int connection = System.Threading.Interlocked.Increment(ref _connectionGeneration);
            bool CanConnect() => !_disposed && connection == ConnectionGeneration && ConfigurationMatches()
                && RdpSessionOperation.IsAuthorized(authorize);
            _connectedTarget = null;
            SetVerifiedConnectedLogin(null);
            _fileDropSession = null;
            _fileDropRemoteSize = default;
            if (!localSession || CurrentSessionId <= 0 || (sessionId > 0 && sessionId != CurrentSessionId) ||
                !HasReadyInput(account, CurrentSessionId)) _ = StopInputAsync();
            if (!localSession) { CurrentSessionId = 0; sessionId = 0; }

            Account = account;
            CaptureOnClick = App.Config.Settings.RdpCaptureOnClick;
            if (CaptureOnClick) ReleasePointerCapture();
            try
            {
                EnsureHost();
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("RdpConsole.EnsureHost", ex);
                SetStatus("控件不可用");
                return (false, ex.Message);
            }

            // Check before session preparation, which may disconnect a working client.
            bool protectPointer = WantsLocalPointerProtection(settings);
            if (ConfigureLocalPointerProtection(protectPointer) is { } pointerError)
                return (false, pointerError);

            RdpSessionOperation.Session? disconnectTarget = null;
            if (localSession && reconnectLogin == null && account.RdpAutoDisconnect && sessionId > 0)
            {
                // Keep the verified login across the address probe. A reused session ID is insufficient.
                var result = RdpSessionOperation.FindConnectionTarget(requestedTarget.User, requestedTarget.Login,
                    requestedTarget.SessionId, sessionId, expectedSession);
                if (result.session is not { } verified)
                    return (false, result.error ?? "无法核实连接前要断开的 Windows 会话。");
                disconnectTarget = verified;
                sessionId = verified.Id;
            }

            // ── 0. 地址：**完全按配置**（用户明确要求：填多少就是多少）──
            //
            //   ★★ 2.17.44：撤销 2.17.43 的"按实时会话号纠正地址"★★
            //
            //   用户原话："你不能修改我的配置地址啊，它会涉及别的服务，填多少就是多少"。
            //
            //   这条必须记住：RdpHost 不只是"内嵌 RDP 连哪"这一个用途，
            //   它还可能被其它服务/流程引用。程序**无权擅自改写**用户的配置。
            //   曾经为了让"账号重登后地址过期"自愈而自动纠写，属于越界。
            //
            //   现在的行为（与 2.17.42 及之前一致）：
            //     · 配置有地址 → 就用它，原样使用，不纠正、不回写；
            //     · 配置为空   → 才去探测（RdpHostProbe）。
            //   地址是否过期由用户自己维护；程序只在**连接结果**上做判断。
            bool autoHost = localSession && configuredHost.Length == 0;
            string? probed = null;
            if (autoHost)
            {
                SetStatus("探测可用的 RDP 地址 …");
                probed = await RdpHostProbe.ProbeAsync(sessionId, null, reconnectToken).ConfigureAwait(true);
            }

            if (!CanConnect()) return (false, "会话授权或连接配置已变更。");
            string host = localSession ? account.ResolveHost(sessionId, probed) : configuredHost;
            string hostSource = autoHost
                ? (probed == null ? "自动探测（没找到）" : "自动探测")
                : "手动配置";

            string user = account.EffectiveRdpUserName;
            string password = ConfigStore.GetPassword(account);

            SetStatus(localSession ? "准备会话 " + sessionId + " …" : "准备连接 " + host + " …");
            LogBus.Info("连接 RDP " + host + " ← " + user,
                localSession ? "会话 " + sessionId + "｜" + hostSource : hostSource);

            // ── 1. 会话准备 ──
            if (disconnectTarget is { } sessionToDisconnect)
            {
                bool CanDisconnect() => account.RdpAutoDisconnect && CanConnect()
                    && AccountScope.Accounts().Any(current => ReferenceEquals(current, account));
                var (prepOk, prepMsg) = RdpSessionOperation.Disconnect(sessionToDisconnect, CanDisconnect);
                Debug("SessionPrepare: " + prepMsg);
                LogBus.Write(prepOk ? LogLevel.Info : LogLevel.Warn, "会话准备：" + prepMsg);
                if (!prepOk) return (false, prepMsg);
            }

            if (!CanConnect()) return (false, "会话授权或连接配置已变更。");
            // ── 2. 配置控件（顺序很重要）──
            try
            {
                Configure(account, settings, host, user, password);
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("RdpConsole.Configure", ex);
                SetStatus("配置失败");
                return (false, "配置 RDP 控件失败：" + ex.Message);
            }

            // ── 2.5 挂连接事件（比轮询 Connected 准确得多，1Remote 就是这么做的）──
            AttachRdpEvents();

            // ── 3. 连接 ──
            try
            {
                SetStatus("正在连接 " + host + " …");
                try
                {
                    var c = (System.Windows.Forms.Control)_ax!;
                    Debug("控件尺寸=" + c.Width + "x" + c.Height + " created=" + c.IsHandleCreated
                          + " visible=" + c.Visible + " 宿主尺寸=" + ActualWidth + "x" + ActualHeight
                          + " 宿主可见=" + IsVisible);
                }
                catch (Exception ex) { Debug("尺寸读取失败: " + ex.Message); }


                bool currentProtection = WantsLocalPointerProtection(settings);
                if (protectPointer != currentProtection
                    && ConfigureLocalPointerProtection(currentProtection) is { } changedPointerError)
                    return (false, changedPointerError);
                if (reconnectLogin != null)
                {
                    var ready = await CheckReconnectAsync(requestedTarget, reconnectLogin,
                        RdpReconnectSession.Stage.Disconnected,
                        CanConnect, reconnectToken);
                    if (ready.Session == null)
                        return (false, ready.Refusal ?? RdpReconnectSession.Cancelled);
                }
                if (!CanConnect()) return (false, "会话授权或连接配置已变更。");
                _lanConnection = lanAgent;
                _localSessionConnection = localSession;
                _ocx!.Connect();
                Debug("Connect() 返回");
            }
            catch (Exception ex)
            {
                Debug("Connect() 抛异常: " + ex.Message);
                SetStatus("连接失败");
                return (false, "Connect() 失败：" + ex.Message);
            }

            // ── 4. 等它连上 ──
            var sw = Stopwatch.StartNew();
            int lastReason = -1;
            int stableHits = 0;
            while (sw.ElapsedMilliseconds < 30000)
            {
                await Task.Delay(300).ConfigureAwait(true);
                if (_disposed || connection != _connectionGeneration || RdpSessionOperation.IsDesktopExiting)
                    return (false, "已取消");
                if (reconnectLogin != null && (reconnectToken.IsCancellationRequested
                    || !CanConnect()))
                {
                    DisconnectTransport();
                    return (false, RdpReconnectSession.Cancelled);
                }

                // 诊断：把扩展断开原因记下来（0 = 没有错误）
                try
                {
                    int reason = (int)_ocx!.ExtendedDisconnectReason;
                    if (reason != lastReason)
                    {
                        lastReason = reason;
                        string desc = "";
                        try { desc = (string)_ocx.GetErrorDescription((uint)reason, (uint)(int)_ocx.Connected); } catch { }
                        Debug("sec=" + (sw.ElapsedMilliseconds / 1000) + " connected=" + (int)_ocx.Connected
                              + " reason=" + reason + " desc=" + desc);
                    }
                }
                catch (Exception ex) { Debug("读状态失败: " + ex.Message); }

                // ★ 必须连续两次观测到 connected==1 才算真连上。
                //   实测：连接瞬间会有一个「已连上又立刻断开」的假信号（服务端会回一句「会话已结束」），
                //   只看一次会把失败当成功。
                {
                    int curState = 0;
                    try { curState = (int)_ocx!.Connected; } catch { }

                    if (curState == 1)
                    {
                        stableHits++;
                        if (stableHits >= 2)
                        {
                            if (reconnectLogin != null)
                            {
                                var verified = await CheckReconnectAsync(requestedTarget, reconnectLogin,
                                    RdpReconnectSession.Stage.Active,
                                    () => HasNativeConnection && CanConnect(),
                                    reconnectToken);
                                if (verified.Session == null)
                                {
                                    if (connection == ConnectionGeneration) DisconnectTransport();
                                    return (false, verified.Refusal ?? RdpReconnectSession.Cancelled);
                                }
                                CurrentSessionId = verified.Session.Id;
                                SetVerifiedConnectedLogin(verified.Session);
                                LogReconnectSuccess(account, verified.Session);
                            }
                            if (!CanConnect())
                            {
                                if (connection == ConnectionGeneration) Disconnect();
                                return (false, "会话授权或连接配置已变更。");
                            }
                            _connectedTarget = requestedTarget;
                            _hasConnected = true;

                            ApplyDpiScale();
                            GiveKeyboardFocus();
                            ConnectionChanged?.Invoke(this, true);
                            PrewarmRelativeInput();
                            if (!localSession)
                            {
                                SetStatus("已连接 · " + host + " · " + user);
                                LogBus.Ok("RDP 已连上 " + account.Caption, "地址 " + host + " · 耗时 " + sw.ElapsedMilliseconds + " ms");
                                return (true, "已连接（" + sw.ElapsedMilliseconds + " ms）");
                            }
                            RdpHostProbe.Remember(sessionId, host);
                            // 自动登录会新建会话：连接成功后必须重新解析真实会话号，不能继续用 0。
                            // ★ 必须轮询等会话出现：刚 Connect() 成功时，
                            //   RDP 服务端可能还没把新会话登记到会话列表里，
                            //   立刻查询会拿不到 → sessionId 仍是 0 →
                            //   BeginInput(0) 报「无效的会话 ID：0」（用户实测）。
                            int activeSessionId = sessionId;
                            if (authorize != null && reconnectLogin == null)
                            {
                                var verified = await WaitForVerifiedRdpAsync(requestedTarget, expectedSession, authorize);
                                if (verified.session == null)
                                {
                                    Disconnect();
                                    return (false, verified.error ?? "已建立画面连接，未能核实指定 Windows 会话。");
                                }
                                activeSessionId = verified.session.Id;
                            }
                            for (int attempt = 0; authorize == null && attempt < 20; attempt++)
                            {
                                try
                                {
                                    var activeSessions = await SessionService.QueryAsync().ConfigureAwait(true);
                                    if (!ConfigurationMatches())
                                        return (false, "账号连接方式已变更，请点「重新连接」。");
                                    var activeSession = SessionService.Find(activeSessions, account.UserName);
                                    if (activeSession != null && activeSession.Id > 0)
                                    {
                                        activeSessionId = activeSession.Id;
                                        Debug("连接后真实会话号=" + activeSessionId
                                              + (sessionId != activeSessionId ? "（由 " + sessionId + " 更新）" : "")
                                              + (attempt > 0 ? "（等待 " + attempt + " 次）" : ""));
                                        break;
                                    }
                                }
                                catch (Exception ex) { Debug("回读会话号失败（第 " + attempt + " 次）: " + ex.Message); }

                                if (attempt == 0) Debug("会话尚未登记，开始轮询等待…");
                                await Task.Delay(500).ConfigureAwait(true);
                            }
                            if (activeSessionId <= 0)
                                Debug("警告：等待 10 秒后仍未拿到会话号，注入代理可能无法投送");

                            // ★ 账号校验：环回地址与会话的对应关系随启动顺序变化，
                            //   地址配错时连接仍会"成功"，但连到的是别人 —— 表现为
                            //   "注入代理投送失败 / 无法进入自由视角"，且没有任何提示。
                            //   这里连上后按实际会话号反查登录用户，与配置比对。
                            try
                            {
                                var verifySessions = await SessionService.QueryAsync().ConfigureAwait(true);
                                if (!ConfigurationMatches())
                                    return (false, "账号连接方式已变更，请点「重新连接」。");
                                SessionInfo? actual = null;
                                foreach (var s in verifySessions)
                                    if (s.Id == activeSessionId) { actual = s; break; }
                                string actualUser = actual?.UserName ?? "";
                                bool mismatch = !string.IsNullOrWhiteSpace(actualUser)
                                    && !string.Equals(actualUser, account.UserName, StringComparison.OrdinalIgnoreCase);

                                if (mismatch && authorize == null)
                                {
                                    // 只提示现状。显式 RDP 地址还可能被其他功能使用。
                                    SessionInfo? target = SessionService.Find(verifySessions, account.UserName);
                                    string hint = target != null
                                        ? "该账号当前在会话 " + target.Id + "，请核对配置的 RDP 地址"
                                        : "该账号当前未登录";
                                    Debug("账号不匹配：配置=" + account.UserName + " 实际=" + actualUser
                                          + " 地址=" + host + " 会话=" + activeSessionId + " · " + hint);
                                    LogBus.Warn("RDP 地址与账号不匹配",
                                        host + " 实际登录的是 " + actualUser + "，不是 " + account.UserName + " · " + hint);

                                    SetStatus("地址不匹配 · " + host + " 实际是 " + actualUser);
                                    return (false, "RDP 地址与账号不符。" + hint + "。");
                                }
                                if (connection == ConnectionGeneration && actual?.IsActive == true
                                    && verifySessions.FindAll(s => s.IsActive
                                        && IsFileDropAccount(s.UserName, account.UserName)).Count == 1)
                                {
                                    await BindFileDropSessionAsync(account.UserName, user, host, activeSessionId, connection);
                                    if (connection != ConnectionGeneration || !ConfigurationMatches())
                                        return (false, "账号连接方式已变更，请点「重新连接」。");
                                }
                            }
                            catch (Exception ex) { Debug("账号校验失败: " + ex.Message); }

                            SetStatus("已连接 · 会话 " + activeSessionId + " · " + account.UserName);

                // ★ 事件触发：RDP **连接成功之后**才查会话。
                //   连接过程中会话状态还在变，那时查没有意义；
                //   连上之后会话号已确定，此时刷新最准确。
                try { Services.AccountStateCenter.Kick(App.Config, "RDP 连接成功 会话" + activeSessionId); } catch { }
                            LogBus.Ok("RDP 已连上 " + account.Caption,
                                "地址 " + host + " · 耗时 " + sw.ElapsedMilliseconds + " ms");
                            _ = DeployInputAfterRdpConnectAsync(account, requestedTarget, disconnectTarget ?? expectedSession,
                                activeSessionId, () => HasNativeConnection && CanConnect());
                            return (true, "已连接（" + sw.ElapsedMilliseconds + " ms）");
                        }
                    }
                    else stableHits = 0;
                }
            }

            if (localSession) RdpHostProbe.Forget(sessionId, host);
            ConnectionChanged?.Invoke(this, false);
            SetStatus("连接超时");
            if (!localSession) return (false, "连接 " + host + " 超时（30 秒）。请核对目标电脑的 RDP 地址和端口。");
            return (false, "连接超时（30 秒）。地址 " + host + " 可能无法落到该会话；"
                         + "请在账号设置里手动指定 RDP 地址（例如 127.0.0.3），或用 1Remote 里能连的那个地址。");
        }

        private async Task DeployInputAfterRdpConnectAsync(Account account, ModuleMessaging.RdpTarget target,
            RdpSessionOperation.Session? expected, int observedSessionId, Func<bool> connectionIsCurrent)
        {
            try
            {
                var (session, error) = await WaitForVerifiedRdpAsync(target, expected, connectionIsCurrent);
                if (!connectionIsCurrent()) return;
                if (session == null)
                {
                    ReportRdpDeploymentFailure(account, observedSessionId, error ?? "未发现该账号的活动 RDP 会话。");
                    return;
                }
                if (observedSessionId > 0 && session.Id != observedSessionId)
                {
                    ReportRdpDeploymentFailure(account, observedSessionId, "连接取得的会话号与 Windows 核实结果不一致。");
                    return;
                }
                SetVerifiedConnectedLogin(session);
                bool SessionStillMatches()
                {
                    if (!connectionIsCurrent()) return false;
                    if (RdpSessionOperation.Inspect(session.Id) is { State: "Active" } current
                        && current.OwnerSid == session.OwnerSid && current.LogonTime == session.LogonTime)
                        return true;
                    ReportRdpDeploymentFailure(account, session.Id, "投送前 Windows 的会话或登录身份发生变化。");
                    return false;
                }

                await BeginInputAsync(session.Id, account, SessionStillMatches);
            }
            catch (Exception ex)
            {
                ReportRdpDeploymentFailure(account, observedSessionId, "连接后核实或投送代理发生异常 · " + ex.GetType().Name);
            }
        }

        private void ReportRdpDeploymentFailure(Account account, int sessionId, string reason)
        {
            ApplicationLog.Write("RDP", "代理投送未完成 · 会话 " + sessionId + " · " + reason, account.UserName);
            InputActivity?.Invoke(this, "注入不可用：" + reason);
        }

        private static async Task<(RdpSessionOperation.Session? session, string? error)> WaitForVerifiedRdpAsync(
            ModuleMessaging.RdpTarget target, RdpSessionOperation.Session? expected, Func<bool> authorize)
        {
            string? error = null;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (!RdpSessionOperation.IsAuthorized(authorize)) return (null, "会话授权已变更。");
                var resolved = RdpSessionOperation.FindLocal(target.User, target.Login, expected?.Id ?? target.SessionId);
                if (resolved.session is { State: "Active" } current)
                {
                    if (expected == null || current.OwnerSid == expected.OwnerSid && current.LogonTime == expected.LogonTime)
                        return (current, null);
                    error = "Windows 会话的原登录已更换。";
                }
                else
                {
                    error = resolved.error ?? "账号的 RDP 会话尚未进入活动状态。";
                }
                await Task.Delay(500).ConfigureAwait(true);
            }
            return (null, error);
        }

        private void Configure(Account account, AppSettings settings, string host, string user, string password)
        {
            var ocx = _ocx!;
            Debug("── Configure 开始 host=" + host + " user=" + user);

            // ── 服务器信息 ──
            ocx.Server = host;
            ocx.UserName = user;
            try { ocx.Domain = ""; } catch (Exception ex) { Debug("Domain 设置失败：" + ex.Message); }
            ocx.Domain = "";
            // 账号级设置优先，没配（=0）才用全局
            int depth = account.RdpColorDepth > 0 ? account.RdpColorDepth
                : (settings.RdpColorDepth > 0 ? settings.RdpColorDepth : 32);
            ocx.ColorDepth = depth;

            // ── 静态设置 ──
            dynamic adv2 = ocx.AdvancedSettings2;
            adv2.RDPPort = account.RdpPort > 0 ? account.RdpPort : 3389;
            adv2.EncryptionEnabled = 1;
            // SmartSizing 由下面的缩放模式统一决定（见 scaleMode 那段），
            // 这里不再写死 false —— 两处冲突会让"拉伸"模式实际不生效。
            // ★ 必须是 true：否则连接后控件拿不到键盘焦点，按键根本进不去。
            //   （之前设成 false 是怕抢焦点，但中控台就是要抢——这是它的本职工作）
            adv2.GrabFocusOnConnect = true;

            // ── 音频、组合键和设备重定向：默认关闭设备共享，账号可单独开启 ──
            adv2.RedirectClipboard = account.RdpRedirectClipboard;
            adv2.RedirectPrinters = account.RdpRedirectPrinters;
            adv2.RedirectDrives = account.RdpRedirectDrives;
            adv2.RedirectSmartCards = account.RdpRedirectSmartCards;
            // 本机 AdvancedSettings2 有 RedirectPorts，没有旧版 RDP 文件的 RedirectComPorts。
            adv2.RedirectPorts = account.RdpRedirectPorts;
            try
            {
                dynamic secured = ocx.SecuredSettings3;
                secured.AudioRedirectionMode = Clamp(account.RdpAudioMode, 0, 2);
                // 普通游戏键盘保持 RDP 原生转发；目标会话接收器只拦配置的热键。
                secured.KeyboardHookMode = Clamp(account.RdpKeyboardHookMode, 0, 2);
            }
            catch (Exception ex) { Debug("音频/组合键属性失败: " + ex.Message); }

            // ── 连接栏 / 全屏 ──
            try
            {
                dynamic a6 = ocx.AdvancedSettings6;
                // 已实测：RelativeMouseMode 连接后可读、写入返回 E_FAIL；
                // 连接前强开会在部分环境让热键/输入链路异常，不再默认改写。
                try { Debug("RelativeMouseMode 当前=" + (bool)a6.RelativeMouseMode); } catch { }
                a6.PublicMode = false;
                a6.DisplayConnectionBar = false;

                // ★ 必须为 0。
                //   =1 时控件会自己处理「退出全屏」，**把 ESC 当成自己的命令**，
                //   导致游戏里按 ESC 关不掉地图（实测反馈）。
                //   我们是窗口内嵌，不需要控件的全屏处理。
                a6.ContainerHandledFullScreen = 0;
            }
            catch { }

            try
            {
                dynamic a7 = ocx.AdvancedSettings7;
                a7.ConnectToAdministerServer = false;
            }
            catch { }

            try
            {
                dynamic a8 = ocx.AdvancedSettings8;
                a8.BitmapPersistence = 0;      // 修错误码 4360
                a8.CachePersistenceActive = 0;
                a8.AudioCaptureRedirectionMode = account.RdpAudioCapture;
                if (account.RdpNetworkConnectionType >= 1 && account.RdpNetworkConnectionType <= 6)
                    a8.NetworkConnectionType = account.RdpNetworkConnectionType;
                if (account.RdpAudioMode == 0)
                    a8.AudioQualityMode = 0;
            }
            catch (Exception ex) { Debug("录音/网络/音频质量属性失败: " + ex.Message); }

            try
            {
                dynamic a9 = ocx.AdvancedSettings9;
                a9.EnableCredSspSupport = true;
                a9.AuthenticationLevel = 0;    // 证书问题也照连
                try { a9.EnableAutoReconnect = true; } catch (Exception ex) { Debug("自动重连属性: " + ex.Message); }
                // 预设只影响 RDP 视觉特效，不覆盖用户已经选定的色深。
                int flags = account.RdpPerformanceFlags;
                a9.PerformanceFlags = flags;
                Debug("性能: Network=" + account.RdpNetworkConnectionType + " PerformanceFlags=0x" + flags.ToString("X"));
            }
            catch (Exception ex) { Debug("性能标志设置失败: " + ex.Message); }

            _scaleFactor = GetDpiScaleFactor();
            Debug("系统 DPI 缩放 = " + _scaleFactor + "%");

            // ── 分辨率（必须在 Connect 之前，范围 200~8192）──
            int w = Clamp(account.RdpWidth > 0 ? account.RdpWidth
                        : (settings.RdpWidth > 0 ? settings.RdpWidth : 1280), 200, 8192);
            int h = Clamp(account.RdpHeight > 0 ? account.RdpHeight
                        : (settings.RdpHeight > 0 ? settings.RdpHeight : 720), 200, 8192);
            ocx.DesktopWidth = w;
            ocx.DesktopHeight = h;

            // SmartSizing 只在“拉伸”模式下开；跟随窗口模式必须关，
            // 否则远端分辨率跟着变 + 再拉一次，画面会糊（1Remote 的做法）。
            int scaleMode = account.RdpScaleMode > 0 || account.RdpScaleMode == 0
                ? account.RdpScaleMode
                : settings.RdpScaleMode;
            _windowsConnectionScaleMode=scaleMode;
            bool stretch = scaleMode == 1 || scaleMode == 3;
            bool smartOk = false;
            try
            {
                adv2.SmartSizing = stretch;
                // 回读确认 OCX 真的接受了这个值（属性可能是只写的）。
                smartOk = (bool)adv2.SmartSizing;
            }
            catch (Exception ex) { Debug("SmartSizing 设置失败：" + ex.Message); }
            Debug("Desktop = " + w + "x" + h + " 色深=" + depth
                  + " Mode=" + scaleMode + " SmartSizing=" + stretch + "(回读 " + smartOk + ")");

            // ★ EnableZoom（IMsRdpExtendedSettings 命名属性）：SmartSizing 官方语义是
            //   **只缩不放**——窗口/全屏大于远端桌面时 1:1 居中留黑边。真 mstsc 的
            //   「智能调整大小」能全屏拉满，靠的就是这个开关放行放大（官方文档：
            //   "allows the user to scale the remote session window above its native
            //   resolution while smart sizing is active"）。必须在 Connect 之前设置；
            //   Win11 24H2 之前的系统没有该属性，失败则维持旧行为（只缩）。
            try
            {
                object v = true;
                ((IMsRdpExtendedSettings)ocx).SetProperty("EnableZoom", ref v);
                Debug("EnableZoom = true（SmartSizing 允许放大铺满）");
            }
            catch (Exception ex) { Debug("EnableZoom 设置失败（旧系统，维持只缩）: " + ex.Message); }

            // ── 密码 ──
            // 实测：目标已登录时根本不需要密码；目标已注销时 Connect() 也会用 UserName 自动登录。
            // ClearTextPassword 在 .NET Core 上拿不到（见 HANDOFF 10.2），不设也不影响。
            if (!string.IsNullOrEmpty(password))
            {
                bool ok;
                string pwdDetail;
                try
                {
                    // 与 1Remote 相同：IMsTscNonScriptable.ClearTextPassword，只写、不能回读密码。
                    // 1Remote 的接口是 IUnknown（不是 Dual），ClearTextPassword 通过 vtable 调用。
                    ((IMsTscNonScriptable)ocx).ClearTextPassword = password;
                    ok = true;
                    pwdDetail = "IMsTscNonScriptable.ClearTextPassword 已设置";
                }
                catch (Exception ex)
                {
                    ok = false;
                    pwdDetail = ex.Message;
                    Debug("ClearTextPassword 设置失败：" + ex.Message);
                }
                Debug("ClearTextPassword ok=" + ok + " · " + pwdDetail);
            }
            else
            {
                Debug("没有保存密码（目标已登录时不影响）");
            }

            // 回读校验：写错属性时能第一时间发现
            try
            {
                Debug("回读: Server=" + (string)ocx.Server + " User=" + (string)ocx.UserName
                      + " Desktop=" + (int)ocx.DesktopWidth + "x" + (int)ocx.DesktopHeight
                      + " Port=" + (int)ocx.AdvancedSettings2.RDPPort
                      + " Audio=" + (int)ocx.SecuredSettings3.AudioRedirectionMode
                      + " Keys=" + (int)ocx.SecuredSettings3.KeyboardHookMode
                      + " Capture=" + (bool)ocx.AdvancedSettings8.AudioCaptureRedirectionMode
                      + " Network=" + (int)ocx.AdvancedSettings8.NetworkConnectionType
                      + " Perf=" + (int)ocx.AdvancedSettings9.PerformanceFlags
                      + " Clipboard=" + (bool)ocx.AdvancedSettings2.RedirectClipboard
                      + " Printers=" + (bool)ocx.AdvancedSettings2.RedirectPrinters
                      + " Drives=" + (bool)ocx.AdvancedSettings2.RedirectDrives
                      + " SmartCards=" + (bool)ocx.AdvancedSettings2.RedirectSmartCards
                      + " Ports=" + (bool)ocx.AdvancedSettings2.RedirectPorts);
            }
            catch (Exception ex) { Debug("回读失败: " + ex.Message); }

            Debug("── Configure 完成");
        }
        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        // ── RDP 事件 ─────────────────────────────────────────────────────────

        private void AttachRdpEvents()
        {
            if (_eventsAttached || _ax == null || _ocx == null) return;
            _eventsAttached = true;
            try
            {
                // AxHost 的 ActiveX 事件在 .NET Core 下不能直接 +=，
                // 这里用轮询做兜底，但把"连上"的判定改得更严格（下面 ConnectAsync 里两次采样）。
                // 1Remote 用 OnConnected 回调是因为它有 aximp 生成的包装类型；
                // 我们是手写 AxHost，没有事件接口，只能轮询——但已经比只采样一次稳。
                Debug("RDP 事件：手写 AxHost 无事件接口，使用加固轮询");
            }
            catch { }
        }

        private bool _eventsAttached;

        /// <summary>
        /// 连接成功后设置远端 DPI 缩放。
        /// 1Remote 在 RdpInitDisplay（连接前）就设，但我们实测连接前必定 E_UNEXPECTED，
        /// connect 之后设才成功——用 vtable 直调 IMsRdpExtendedSettings::set_Property。
        /// </summary>
        private void ApplyDpiScale()
        {
            // 实测结论（见 HANDOFF 12.4）：IMsRdpExtendedSettings::set_Property 在本机
            // 对 DesktopScaleFactor / DeviceScaleFactor 一律返回 E_UNEXPECTED，
            // 无论连接前后、无论 Stdcall 还是 Winapi 约定。
            // 接口本身是通的（QI 成功、slot 存在），是 RDP 控件自身不接受这两个属性。
            //
            // 所以 DPI 不做远端设置：远端始终按 100% 渲染，
            // 宿主侧用 CoordinateMapper 做「UI 像素 ↔ 远端像素」换算来消化本机 150% 缩放。
            Debug("本机 DPI=" + _scaleFactor + "%，远端保持 100%（属性设置不受支持，见 HANDOFF 12.4）");
        }

        /// <summary>读取系统 DPI 缩放（100 = 100%）。</summary>
        private static uint GetDpiScaleFactor()
        {
            try
            {
                using var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
                double dpi = g.DpiX;
                if (dpi <= 0) return 100;
                uint scale = (uint)Math.Round(dpi / 96.0 * 100.0);
                // RDP 只接受 100~500 的档位
                if (scale < 100) scale = 100;
                if (scale > 500) scale = 500;
                return scale;
            }
            catch { return 100; }
        }

        /// <summary>
        /// 窗口尺寸变化后热更新远端分辨率（照 1Remote 的 ReSizeRdpToControlSize）。
        /// ★ 拖动窗口时鼠标按住会连续触发，必须等松手再改，否则闪屏。
        /// </summary>
        // ── 跟随窗口模式的尺寸协商（防抖 + 全局串行）────────────────────────
        //
        // ★ 为什么必须防抖（实测 + 事故报告）：
        //   1. 拖动窗口边缘时 SizeChanged 每帧触发，直接回调会把
        //      UpdateSessionDisplaySettings 打成高频调用；
        //   2. 切标签/切布局会让控件短暂离开视觉树再挂回，尺寸会经历
        //      "变小 → 归零 → 恢复"，直接回调等于每次都重新协商一次；
        //   3. 0x119 事故中「拖动/缩放时反复 UpdateSessionDisplaySettings」
        //      被列为高风险组合，必须收敛成"停手之后只协商一次"。
        //
        // ★ 为什么必须串行：同屏多画面时 4 个画面会同时重协商，
        //   而 Minitorch 的显示驱动路径经不起并发重协商。全局信号量保证
        //   同一时刻只有一个画面在改远端分辨率。

        /// <summary>尺寸停止变化后等待多久才协商（毫秒）。</summary>
        public const int ResizeSettleMs = 500;
        // A discrete fullscreen toggle already has final local bounds at Loaded. Keep a
        // shorter debounce for consecutive toggles before asking the remote to resize.
        private const int FullScreenResizeSettleMs = 100;

        // ★ 一次性防抖：改用 CancellationTokenSource + Task.Delay 等待，
        //   不再新建 DispatcherTimer（AGENTS.md 性能约束）。
        private CancellationTokenSource? _resizeDebounceCts;
        private bool _fullScreenViewportPending;
        private int _fullScreenViewportVersion;

        /// <summary>全局串行：同一时刻只允许一个画面重协商远端分辨率。</summary>
        private static readonly System.Threading.SemaphoreSlim ResizeGate = new(1, 1);

        internal void BeginFullScreenViewportChange()
        {
            _fullScreenViewportPending = true;
            _fullScreenViewportVersion++;
            _stretchRefit?.Abort();
            _stretchRefit = null;
            _resizeDebounceCts?.Cancel();
            _resizeDebounceCts?.Dispose();
            _resizeDebounceCts = null;
        }

        internal void EndFullScreenViewportChange()
        {
            int version = _fullScreenViewportVersion;
            if (!IsVisible || !IsConnected)
            {
                _fullScreenViewportPending = false;
                return;
            }
            if (Dispatcher.HasShutdownStarted) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed || version != _fullScreenViewportVersion) return;
                _fullScreenViewportPending = false;
                QueueCaptureClipRefresh();
                if (UsesFreeRdp) return;
                if (ViewportScreenRect() is not { } rect) return;

                Debug("全屏切换视口已稳定 · x=" + rect.left + " y=" + rect.top
                    + " " + rect.width + "x" + rect.height);
                SyncMapperViewport(rect.width, rect.height);
                ScheduleViewportResize(rect.width, rect.height, FullScreenResizeSettleMs);
                // WPF has already applied the new native size. Preserve SmartSizing
                // and repaint without briefly changing the host dimensions again.
                ApplyStretchRefit(resizeHost: false);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 视口尺寸变了：只记录目标，重置防抖计时器。
        /// 真正的协商在 <see cref="CommitPendingResizeAsync"/> 里做。
        /// ★ 原来挂一个 500ms DispatcherTimer 在 UI 线程空等；现在改为后台
        ///   Task.Delay 等待「停手 500ms」，到点再回 UI 线程协商 —— UI 线程
        ///   不再被一个空转的定时器占着。
        /// </summary>
        public void NoteViewportSizeChanged()
        {
            if (!_fullScreenViewportPending && ViewportScreenRect() is { } rect)
                ScheduleViewportResize(rect.width, rect.height);
        }

        private void ScheduleViewportResize(int width, int height, int settleMs = ResizeSettleMs)
        {
            if (_disposed || !_hasConnected || _ocx == null || width < 200 || height < 200) return;
            if (_windowsConnectionScaleMode != 0) return;
            int generation = ConnectionGeneration;

            _resizeDebounceCts?.Cancel();
            _resizeDebounceCts?.Dispose();
            _resizeDebounceCts = new CancellationTokenSource();
            var token = _resizeDebounceCts.Token;
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(settleMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                try
                {
                    if (Dispatcher.HasShutdownStarted) return;
                    await Dispatcher.InvokeAsync(
                        () => CommitPendingResizeAsync(width, height, generation, token)).Task.Unwrap();
                }
                catch { }
            });
        }

        /// <summary>防抖到期后真正协商一次远端分辨率。</summary>
        private async Task CommitPendingResizeAsync(int w, int h, int generation, CancellationToken token)
        {
            if (token.IsCancellationRequested || _disposed || _fullScreenViewportPending || !_hasConnected
                || _ocx == null || generation != ConnectionGeneration) return;
            if (_windowsConnectionScaleMode != 0) return;

            // 鼠标还按着就先不协商。新的视口或全屏切换会取消此目标。
            for (int i = 0; i < 20 && System.Windows.Input.Mouse.LeftButton
                     == System.Windows.Input.MouseButtonState.Pressed; i++)
                await Task.Delay(300, token).ConfigureAwait(true);

            await ResizeGate.WaitAsync(token).ConfigureAwait(true);
            try
            {
                if (token.IsCancellationRequested || _disposed || _fullScreenViewportPending || !_hasConnected
                    || _ocx == null || generation != ConnectionGeneration) return;
                if (_windowsConnectionScaleMode != 0) return;
                try
                {
                    if (Math.Abs((int)_ocx.DesktopWidth - w) <= 1 &&
                        Math.Abs((int)_ocx.DesktopHeight - h) <= 1) return;
                }
                catch { }

                _ocx.UpdateSessionDisplaySettings(w, h, w, h, 0, _scaleFactor, 100);
                Debug("热更新分辨率 -> " + w + "x" + h + " scale=" + _scaleFactor);
            }
            catch (Exception ex)
            {
                // 0x8000FFFF 在未连接完成时会抛，忽略即可
                Debug("热更新分辨率失败：" + ex.Message);
            }
            finally
            {
                ResizeGate.Release();
            }
        }

        /// <summary>
        /// 立即协商（兼容旧调用点）。不做防抖，仅供显式全屏/自适应切换使用。
        /// 拖动与切标签走 <see cref="NoteViewportSizeChanged"/>。
        /// </summary>
        public async void RequestResize(Version _ = default)
        {
            try
            {
                if (!_hasConnected || _ocx == null) return;
                if (_windowsConnectionScaleMode != 0) return;
                // 远端分辨率用物理像素，不能使用 DIP，否则 150% DPI 下会缩小成 2/3。
                var rect = ViewportScreenRect();
                if (rect == null) return;

                // 等鼠标松开
                for (int i = 0; i < 20; i++)
                {
                    if (System.Windows.Input.Mouse.LeftButton != System.Windows.Input.MouseButtonState.Pressed) break;
                    await Task.Delay(300).ConfigureAwait(true);
                }

                int w = rect.Value.width;
                int h = rect.Value.height;
                if (w < 200 || h < 200) return;

                // 控件默认宽是 288，不能拿它当目标
                try
                {
                    if (Math.Abs((int)_ocx.DesktopWidth - w) <= 1 &&
                        Math.Abs((int)_ocx.DesktopHeight - h) <= 1) return;
                }
                catch { }

                _ocx.UpdateSessionDisplaySettings(w, h, w, h, 0, _scaleFactor, 100);
                Debug("热更新分辨率 -> " + w + "x" + h + " scale=" + _scaleFactor);
            }
            catch (Exception ex)
            {
                // 0x8000FFFF 在未连接完成时会抛，忽略即可
                Debug("热更新分辨率失败：" + ex.Message);
            }
        }

        // ── 输入注入 ─────────────────────────────────────────────────────────

        /// <summary>
        /// 画面连上后投送注入代理。
        /// 注意：这一步是**可选增强**——失败了画面照样能用（只是不能转视角），不阻塞连接。
        /// </summary>
        private async Task BeginInputAsync(int sessionId, Account account, Func<bool>? canDeploy = null)
        {
            if (!CanDeliverLocalAgent(account) || !RdpSessionOperation.IsAuthorized(canDeploy)) return;
            if (ManualAgentMode.Enabled)
            {
                if (!InjectEnabled || _disposed) return;
                if (RelayClient.FindLiveForAccount(account, sessionId, out _) is { DeliveryMode: AgentDeliveryMode.Manual } manual)
                    await AttachManualRelayAsync(account, manual).ConfigureAwait(false);
                else
                    await ManualAgentMode.StartWaitingAsync(sessionId, account.UserName, account.Id).ConfigureAwait(false);
                return;
            }
            if (AgentSync.InstallingComponents)
            {
                ReportRdpDeploymentFailure(account, sessionId, "投送引擎正在更新，请在更新完成后重试。");
                return;
            }
            // ★ 不能要求 InputAllowed（前台 + 可见）。
            //   多账号挂机时后台账号的 Console 不在 ViewportHost 里、也不是前台，
            //   InputAllowed 恒为 false，导致通道根本建不起来 → 监控层反复重试
            //   → 同一账号出现多个 --relay 进程（会话 3 一度有两个），
            //   表现为"无法自由切换账号"（用户实测）。
            //   通道属于连接状态，与"是否正在看这个画面"解耦；前台限制只用于拦截键鼠消息。
            // ★★ 每一种提前返回都必须留痕。★★
            //   原来这三条判断合并成一个 return，一条日志都没有 ——
            //   用户看到的现象是「监控说投送成功，但根本没有代理进程」，
            //   而我花了很久才定位到是这个静默 return。
            if (!InjectEnabled)
            {
                ReportRdpDeploymentFailure(account, sessionId, "当前会话已禁用代理投送。");
                return;
            }
            if (_disposed)
            {
                Debug("投送跳过：Console 已销毁（会话 " + sessionId + "）");
                return;
            }
            if (System.Threading.Interlocked.CompareExchange(ref _inputStartPending, 1, 0) != 0)
            {
                // 上一次投送还没结束（DeployAsync 最长等 20 秒）。
                // 记一条，否则"永远投送不出去"完全无从排查。
                Debug("投送跳过：上一轮投送仍在进行中（会话 " + sessionId + "）");
                return;
            }

            // ★ 已有可用通道且会话号相同 → 直接复用，绝不重复投送。
            //   RelayClient 每次投送都会新建一条命名管道和一个代理进程，
            //   重复投送会在同一会话里留下多个 --relay（实测会话 4 出现三个），
            //   它们争用同一个桌面输入，表现为"切到该账号后操作异常 / 无法切换"。
            if (HasReadyInput(account, sessionId))
            {
                System.Threading.Interlocked.Exchange(ref _inputStartPending, 0);
                Debug("通道已存在且会话相同（" + sessionId + "），跳过重复投送");
                return;
            }

            // ★ 同一会话正在投送中 → 直接放弃。
            //   _inputStartPending 只防同一 Console 重入，挡不住不同路径
            //   （监控投送 / 切页重建 / 连接后投送）同时进入同一会话。
            if (!DeployingSessions.TryAdd(sessionId, 0))
            {
                System.Threading.Interlocked.Exchange(ref _inputStartPending, 0);
                Debug("会话 " + sessionId + " 正在投送中，本次跳过");
                return;
            }

            // ★ 2026-11-24 P0-3：不可恢复错误已暂停投送时，手动入口（重新连接 /
            //   修复注入代理后重连）在这里复检一次：引擎已 Ready → 清标志放行重投；
            //   仍非 Ready → 提示当前卡点并跳过（不进入 DeployAsync，避免又一轮
            //   必败投送把日志刷起来）。周期自动恢复由 StartAutoResumeWatch 负责。
            if (_deployHalted)
            {
                System.Threading.Interlocked.Exchange(ref _inputStartPending, 0);
                DeployingSessions.TryRemove(sessionId, out _);
                _ = ResumeIfEngineReadyAsync(sessionId, account);
                return;
            }
            try
            {
                // ★ 硬超时：DeployAsync 内部虽有 20 秒超时，
                //   但异常路径下可能不返回，导致 _inputStartPending 永久为 1、
                //   后续所有投送被永久静默挡掉（用户实测过这个症状）。
                var core = BeginInputCore(sessionId, account, canDeploy);
                var finished = await Task.WhenAny(core, Task.Delay(45000));
                if (finished != core)
                    ReportRdpDeploymentFailure(account, sessionId, "等待投送结果超过 45 秒。");
                else
                    await core;   // 传播内部异常
            }
            catch (Exception ex)
            {
                ReportRdpDeploymentFailure(account, sessionId, "代理投送异常 · " + ex.GetType().Name);
                Debug("投送异常：" + ex.Message);
            }
            finally
            {
                DeployingSessions.TryRemove(sessionId, out _);
                // ★ 必须在这里兜底重置：BeginInputCore 内部若提前 return，
                //   它自己的 finally 只覆盖内部逻辑；这条外层路径要保证标志一定归零，
                //   否则后续所有投送都会被 "已在进行中" 挡掉（表现为通道再也建不起来）。
                System.Threading.Interlocked.Exchange(ref _inputStartPending, 0);
            }
        }

        /// <summary>正在投送的会话号集合（跨 Console 实例，按会话去重）。</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte>
            DeployingSessions = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();

        private async Task BeginInputCore(int sessionId, Account account, Func<bool>? canDeploy)
        {
            long deliveryRevision = ManualAgentMode.LocalDeliveryRevision;
            bool Authorized() => deliveryRevision == ManualAgentMode.LocalDeliveryRevision && !ManualAgentMode.Enabled
                && CanDeliverLocalAgent(account) && RdpSessionOperation.IsAuthorized(canDeploy);
            if (!Authorized()) return;
            _traceSw = System.Diagnostics.Stopwatch.StartNew();
            RefreshUiCache();
            InputTrace.Write("BIC_ENTER", "实例=" + _inst + " 会话=" + sessionId + " 本Console.Input=" + TraceId(Input)
                + " 当前跟踪会话=" + CurrentSessionId + " _activeState=" + _activeState
                + " IsVisible=" + _uiVisibleCache + " IsConnected=" + IsConnected
                + " 调用方=" + InputTrace.Caller());
            await StopInputAsync().ConfigureAwait(true);
            if (!Authorized()) return;
            int generation = System.Threading.Interlocked.Increment(ref _inputGeneration);

            // ★ 投送前清理该会话遗留的孤儿代理进程。
            //   重复投送会在同一会话留下多个 --relay，它们争用同一桌面输入，
            //   表现为切到该账号后操作异常（实测会话 4 出现两个）。
            try { Services.RelayClient.KillOrphanAgents(sessionId); } catch { }

            CurrentSessionId = sessionId;
            try
            {
                ToggleHotkey = App.Config.Settings.LockHotkey;

                var relay = new RelayClient(account.UserName, sessionId);
                // ★ ConfigureAwait(false)：投送包含 schtasks 建任务 + 等代理连回管道，
                //   最长 20 秒。若回到 UI 线程继续，界面会在这段时间无法响应
                //   （用户实测：多账号自动投送时卡死）。后续对控件的操作会显式切回 UI。
                // ★ 事件触发：投送前后会话状态会变（代理起来、通道建立）。
                try { Services.AccountStateCenter.Kick(App.Config, "投送开始 会话" + sessionId); } catch { }
                var (ok, msg) = await relay.DeployAsync(account).ConfigureAwait(false);
                try { Services.AccountStateCenter.Kick(App.Config, "投送" + (ok ? "成功" : "失败") + " 会话" + sessionId); } catch { }
                InputTrace.Write("DEPLOY_RESULT", "会话=" + sessionId + " ok=" + ok
                    + " AgentPid=" + relay.AgentPid + " BrokerBacked=" + relay.BrokerBacked
                    + " IsConnected=" + relay.IsConnected + " msg=" + msg
                    + " 距投送开始=" + (_traceSw == null ? "n/a" : _traceSw.ElapsedMilliseconds + "ms"));

                // 只保留"失败"与"关键身份"这类有用信息，正常成功路径不刷日志。
                if (!ok) Debug("投送失败：会话 " + sessionId + " · " + msg);

                if (!ok)
                {
                    relay.Dispose();
                    ReportRdpDeploymentFailure(account, sessionId, msg);
                    // ★ 2026-11-24 修「投送失败不反馈」：触发顶栏引擎重查（版本不符/服务异常会立刻显示真实态）
                    Services.AgentSync.RequestRecheck("投送失败：" + msg);

                    // ★ 2026-11-24 P0-3：先分类再决定要不要重试。
                    //   不可恢复（agent 缺失/版本不符/服务未安装未运行）→ 停止退避重投
                    //   （重试必失败 + 每 10 秒刷日志 = 用户抱怨的「疯狂尝试注入」），
                    //   保留手动与自动恢复入口；
                    //   可恢复（瞬时/超时/管道抖动）→ 维持既有指数退避。
                    var (unrecoverable, reason) = ClassifyDeployFailure(msg);
                    if (unrecoverable)
                    {
                        HaltDeploy(reason, msg);
                        return;
                    }
                    // ★ 投送失败同样重试：会话刚登录/杀软临时拦截都可能是一过性的
                    ScheduleInputRebuild("投送失败");
                    return;
                }

                // ★ 这里只判"是否过期/已销毁"，不判 InputAllowed。
                //   否则后台账号投送成功后会被立刻丢弃，代理成了孤儿进程，
                //   监控层又重试 → 同一会话出现多个 --relay（实测会话 3 有两个）。
                if (generation != _inputGeneration || _disposed || !Authorized())
                {
                    relay.Dispose();
                    return;
                }

                // 界面所有权与注册表同步提交。即使账号在后台，也保留代理供自动化接单。
                bool installed = await Dispatcher.InvokeAsync(() =>
                {
                    if (generation != _inputGeneration || _disposed || !Authorized())
                        return false;

                    relay.RestoreAfterEngineUpdate = RestartRetiredAgentAsync;
                    if (!RelayClient.TryRegister(sessionId, relay)) return false;
                    AttachInputRelay(relay);
                    return true;
                }).Task.ConfigureAwait(false);
                if (!installed) relay.Dispose();
            }
            catch (Exception ex)
            {
                Debug("建立输入通道异常：" + ex.Message);
                ReportRdpDeploymentFailure(account, sessionId, "建立代理通道异常 · " + ex.GetType().Name);
                ScheduleInputRebuild("建立异常");
            }
            finally { System.Threading.Interlocked.Exchange(ref _inputStartPending, 0); }
        }

        internal async Task AttachManualRelayAsync(Account account, RelayClient relay)
        {
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(() => AttachManualRelayAsync(account, relay)).Task.Unwrap().ConfigureAwait(false);
                return;
            }
            bool Authorized() => !_disposed && InjectEnabled && ManualAgentMode.Enabled && CanDeliverLocalAgent(account) &&
                ReferenceEquals(Account ?? _boundAccount, account) && relay.DeliveryMode == AgentDeliveryMode.Manual &&
                ReferenceEquals(RelayClient.FindLiveForAccount(account, relay.SessionId, out _), relay);
            if (!Authorized() || ReferenceEquals(Input?.Relay, relay)) return;
            await StopInputAsync();
            if (!Authorized() || Input != null) return;
            CurrentSessionId = relay.SessionId;
            ToggleHotkey = App.Config.Settings.LockHotkey;
            AttachInputRelay(relay);
        }

        private Action? _detachInputRelayEvents;

        private void AttachInputRelay(RelayClient relay)
        {
            var input = new SessionInput(relay, ownsRelay: relay.DeliveryMode != AgentDeliveryMode.Manual) { Sensitivity = 1.0 };
            LookSensitivity = App.Config.Settings.LookSensitivity > 0
                ? App.Config.Settings.LookSensitivity : AppSettings.DefaultLookSensitivity;
            input.Mapper.RemoteWidth = relay.ScreenWidth;
            input.Mapper.RemoteHeight = relay.ScreenHeight;
            Input = input;
            input.Activity += (_, text) => InputActivity?.Invoke(this, text);
            relay.HotkeyPressed += Hotkey;
            relay.StateChanged += StateChanged;
            _detachInputRelayEvents = () =>
            {
                relay.HotkeyPressed -= Hotkey;
                relay.StateChanged -= StateChanged;
            };
            RefreshViewport();
            SyncRelayHotkey("代理就绪");
            InputActivity?.Invoke(this, "注入通道已连接");
            PrewarmRelativeInput();

            void Hotkey(RelayClient _, string key)
            {
                try { OnRelayHotkey(input, key); } catch { }
            }

            void StateChanged(RelayClient _, bool connected)
            {
                if (connected || relay.RetiringForEngineUpdate) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ReferenceEquals(Input, input)) return;
                    _inputUsable = false;
                    if (_captured) ReleaseCapture("相对输入通道断开");
                    ScheduleInputRebuild("通道断开");
                }));
            }
        }

        /// <summary>
        /// 只让**当前这条注入连接失效**，用于 Broker 服务更新等场景。
        ///
        /// ★ 为什么不用 SetForegroundActive(false)：
        ///   那是"前台/后台"语义，会一并改 _activeState、关掉 HotkeyArmed、
        ///   释放捕获、卸载鼠标钩子。而这些与"代理连接指向旧服务登记表"毫无关系。
        ///   实测（2026-11-20 03:12）服务更新后就是这么把热键打死、且无人恢复的。
        ///
        /// 这里只处置通道本身：StopInputAsync 会递增 generation、注销注册表、
        /// Dispose 旧 RelayClient（向旧服务发 stop），前台状态一概不碰。
        /// </summary>
        public void InvalidateAgentConnection()
        {
            try
            {
                if (Input == null) return;
                InputTrace.Write("INVALIDATE_AGENT", "仅失效代理连接（不碰前台资格）会话=" + CurrentSessionId
                    + " Input=" + TraceId(Input) + " HotkeyArmed=" + HotkeyArmed
                    + " _activeState=" + _activeState);
                _ = StopInputAsync();
            }
            catch (Exception ex) { Debug("失效代理连接异常：" + ex.Message); }
        }

        private Task<bool> RestartRetiredAgentAsync(RelayClient retired)
            => Dispatcher.InvokeAsync(async () =>
            {
                var account = Account;
                int sessionId = CurrentSessionId;
                bool brokerBacked = retired.BrokerBacked;
                var minimum = brokerBacked ? AgentSync.RequiredAgentVersion : AgentSync.ScheduledAgentMinimum;
                if (_disposed || account == null
                    || account.Id != retired.AccountId || sessionId != retired.SessionId
                    || !CanDeliverLocalAgent(account) || ManualAgentMode.Enabled || !AccountScope.IsAllowed(account, App.Config)
                    || brokerBacked != App.Config.Settings.UseBrokerChannel
                    || !retired.RetiredAgentHasExited()
                    || WtsSessionQuery.ReadIdentity(sessionId)?.LogonTime != retired.AgentSessionLogon
                    || SystemLauncher.DescribeSessionOnline(sessionId, account.UserName) != null)
                    return false;
                if (Input?.Relay is { } existing && !ReferenceEquals(existing, retired))
                    return existing.IsLiveNow() && existing.BrokerBacked == brokerBacked
                        && EngineComponentVersions.MeetsMinimum(existing.RunningAgentVersion, minimum);
                string path = brokerBacked ? BrokerInstall.AgentExe : AgentSync.ScheduledAgentPath;
                if (EngineComponentVersions.RunningInstalledAgents(path).Values.Any(id => id == sessionId || id == 0))
                    return false;
                if (ReferenceEquals(Input?.Relay, retired)) await StopInputAsync();
                _deployHalted = false;
                _haltedReason = "";
                StopAutoResumeWatch();
                ResetRebuildCounter();
                await BeginInputAsync(sessionId, account);
                return Input?.Relay is { } replacement && !ReferenceEquals(replacement, retired)
                    && replacement.IsLiveNow() && replacement.BrokerBacked == brokerBacked
                    && EngineComponentVersions.MeetsMinimum(replacement.RunningAgentVersion, minimum);
            }).Task.Unwrap();

        private void BeginInput(int sessionId, Account account) => _ = BeginInputAsync(sessionId, account);

        private async Task StopInputAsync()
        {
            var traceOld = Input;
            // ★ 后台线程也会走到这里（InvalidateAgentConnection / Dispose），
            //   所以只读缓存，绝不碰 IsVisible 本体。
            InputTrace.Write("STOP_ENTER", "实例=" + _inst + " 谁调的=" + InputTrace.Caller()
                + " 将被停的Input=" + TraceId(traceOld)
                + " 跟踪会话=" + CurrentSessionId + " _activeState=" + _activeState
                + " IsVisible=" + _uiVisibleCache + " IsConnected=" + IsConnected
                + " _disposed=" + _disposed
                + " 距本Console投送开始=" + (_traceSw == null ? "n/a" : _traceSw.ElapsedMilliseconds + "ms"));
            System.Threading.Interlocked.Increment(ref _inputGeneration);
            // ★ 停掉等待中的重建定时器：否则"主动停止"会被当成"通道断开"，
            //   重建 → 再停 → 再重建，形成死循环。
            try { _rebuildCts?.Cancel(); } catch { }
            try { _rebuildCts?.Dispose(); } catch { }
            _rebuildCts = null;

            var old = Input;
            Input = null;
            var detach = _detachInputRelayEvents;
            _detachInputRelayEvents = null;
            detach?.Invoke();
            _inputUsable = false;
            _probingInput = null;
            _inputReadiness = null;
            if (old != null)
            {
                void ReleaseStoppedCapture()
                {
                    if (ReferenceEquals(_captureInput, old)) ReleaseCapture("相对输入通道关闭");
                }
                if (Dispatcher.CheckAccess()) ReleaseStoppedCapture();
                else Dispatcher.InvokeAsync(ReleaseStoppedCapture, System.Windows.Threading.DispatcherPriority.Input);
            }

            // 从全局注册表注销，避免自动化流程拿到已断开的通道
            try
            {
                if (old != null && old.Relay.DeliveryMode != AgentDeliveryMode.Manual)
                    RelayClient.Unregister(old.Relay.SessionId, old.Relay);
            }
            catch { }

            if (old == null)
            {
                InputTrace.Write("STOP_NOOP", "没有可停的通道（Input 已为 null）跟踪会话=" + CurrentSessionId);
                return;
            }
            await Task.Run(() =>
            {
                InputTrace.Write("STOP_DISPOSE", "开始 Dispose 会话=" + CurrentSessionId + " Input=" + TraceId(old)
                    + " 距投送开始=" + (_traceSw == null ? "n/a" : _traceSw.ElapsedMilliseconds + "ms"));
                try { old.Dispose(); } catch { }
            }).ConfigureAwait(true);
            InputTrace.Write("STOP_DONE", "已停会话=" + CurrentSessionId + " 距投送开始=" + (_traceSw == null ? "n/a" : _traceSw.ElapsedMilliseconds + "ms"));
        }

        /// <summary>
        /// 用**物理像素**同步坐标换算的比例。
        /// 不能用 ActualWidth（DIP）：本机 150% DPI 下会小 1/3，
        /// 换算出来的远端坐标就整体偏大 → 点击位置向右下偏移。
        /// </summary>
        private void SyncMapperViewport(int width, int height)
        {
            var input = Input;
            if (input == null) return;

            int remoteW = input.Mapper.RemoteWidth > 0 ? input.Mapper.RemoteWidth : 1280;
            int remoteH = input.Mapper.RemoteHeight > 0 ? input.Mapper.RemoteHeight : 720;

            input.Mapper.Update(remoteW, remoteH, width, height);
            if (VerboseLog) Debug("坐标视口(物理像素)=" + width + "x" + height
                  + " 远端=" + remoteW + "x" + remoteH + " · " + input.Mapper.Describe());
        }

        private DispatcherOperation? _stretchRefit;
        // Windows selects SmartSizing before Connect. Keep resize handlers on that
        // same choice until the saved preference is applied to a new connection.
        private int _windowsConnectionScaleMode;
        internal int WindowsConnectionScaleMode=>_windowsConnectionScaleMode;

        /// <summary>
        /// 拉伸模式下的重新铺满。
        ///
        /// 只重新应用 SmartSizing，**不调用 UpdateSessionDisplaySettings**：
        /// 用户明确要求「不改远端分辨率，只有本地显示缩放」。
        ///
        /// 多次 SizeChanged 共用一个后台优先级的 UI 回调，执行时读取视口的实际尺寸。
        /// </summary>
        private void ScheduleStretchRefit()
        {
            if (_disposed || _fullScreenViewportPending || _windowsConnectionScaleMode is not (1 or 3)
                || Dispatcher.HasShutdownStarted || _stretchRefit?.Status == DispatcherOperationStatus.Pending) return;

            _stretchRefit = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _stretchRefit = null;
                if (!_fullScreenViewportPending) ApplyStretchRefit();
            }));
        }

        /// <summary>把控件重新按当前宿主尺寸铺满（不改远端分辨率）。</summary>
        public void ApplyStretchRefit() => ApplyStretchRefit(resizeHost: true);

        private void ApplyStretchRefit(bool resizeHost)
        {
            try
            {
                if (_disposed || _ocx == null || !_hasConnected) return;
                int mode = _windowsConnectionScaleMode;
                if (mode != 1 && mode != 3) return;

                if (_host == null || _host.ActualWidth < 4 || _host.ActualHeight < 4) return;

                // ★★ 不能再"先关再开"（2.17.3 修）。★★
                //
                //   原写法：
                //       adv2.SmartSizing = false;   ← 这一拍控件按 1:1 显示原始 1920x1080
                //       adv2.SmartSizing = true;    ← 再按客户区缩放
                //
                //   用户录屏抓到了中间那一帧：RDP 内层渲染窗口是 1920x1080，
                //   而外层 WindowsFormsHost 只有 771x395 —— 画面整个放大溢出窗口，
                //   就是用户描述的"明显是缩放了"。
                //
                //   「属性值没变不触发重算」这个担心是对的，但代价是必然露出一帧未缩放的原始画面。
                //   改用**不改变语义的刷新方式**：
                //     · 已经是 true 时，直接调用控件的重绘 + 尺寸重设，不碰 SmartSizing；
                //     · 只有当前状态确实是 false 才打开它（那本来就需要一帧）。
                dynamic adv2 = _ocx.AdvancedSettings2;

                bool current = true;
                try { current = (bool)adv2.SmartSizing; } catch { current = true; }

                if (!current)
                {
                    // 确实没开：打开它（这一帧本来就需要重算，无法避免）
                    try { adv2.SmartSizing = true; } catch { }
                }

                if (!resizeHost)
                {
                    _ax?.Invalidate(true);
                    return;
                }

                // 已经是拉伸状态：用"宿主尺寸没变也强制重铺"的替代手段 ——
                // 让 WinForms 宿主把尺寸重设一次，ActiveX 会按新客户区重新布局内容，
                // 全程 SmartSizing 保持开启，不会露出未缩放的中间帧。
                try
                {
                    var h = _host;
                    if (h != null && h.ActualWidth > 4 && h.ActualHeight > 4)
                    {
                        double w = h.Width, ht = h.Height;
                        // 微调 1 DIP 再改回：触发 WM_SIZE，控件按当前客户区重铺内容。
                        h.Width = w - 1;
                        h.Height = ht - 1;
                        h.Width = w;
                        h.Height = ht;
                    }
                }
                catch { }

                Debug("拉伸重铺 hwnd=" + (_host.Handle) + " " + _host.ActualWidth.ToString("0") + "x" + _host.ActualHeight.ToString("0"));
            }
            catch { }
        }

        /// <summary>画面尺寸变化时同步坐标换算。</summary>
        public void RefreshViewport()
        {
            if (!_fullScreenViewportPending && Input != null && ViewportScreenRect() is { } rect)
                SyncMapperViewport(rect.width, rect.height);
        }

        /// <summary>鼠标在画面内的位置 → 远端坐标。</summary>
        public (int x, int y) MapPoint(double uiX, double uiY)
        {
            if (Input == null) return (-1, -1);
            return Input.Mapper.ToRemote(uiX, uiY);
        }

        /// <summary>断开画面连接（不注销目标会话）。</summary>
        public void Disconnect()
        {
            _localReconnect?.Cancel();
            DisconnectTransport();
        }

        private void DisconnectTransport()
        {
            SetVerifiedConnectedLogin(null);
            if (DisconnectFreeRdp()) return;
            System.Threading.Interlocked.Increment(ref _connectionGeneration);
            _fileDropSession = null;
            ReleaseCapture("断开画面");
            UninstallMouseHook();
            _ = StopInputAsync();
            try
            {
                if (_ocx != null && ReadNativeConnectionState() != 0)
                {
                    // ActiveX may still report Connected after Disconnect() returns.
                    _nativeDisconnectRequested = true;
                    _ocx.Disconnect();
                }
            }
            catch { }
            ConnectionChanged?.Invoke(this, false);
        }

        /// <summary>全屏/自适应时更新远端分辨率。</summary>
        public void UpdateDisplaySize(int width, int height)
        {
            try
            {
                if (_ocx == null || !IsConnected) return;
                if (width < 200 || height < 200) return;
                _ocx.UpdateSessionDisplaySettings(width, height, width, height, 0, 100, 100);
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stretchRefit?.Abort();
            _stretchRefit = null;
            _localReconnect?.Cancel();
            DisconnectFreeRdp();
            DetachExperimentalRdp();
            RdpFileDropPortal.SetRegistered(this, false);
            DetachFileDropEvents();
            try { _resizeDebounceCts?.Cancel(); } catch { }
            try { _resizeDebounceCts?.Dispose(); } catch { }
            _resizeDebounceCts = null;
            try { _rebuildCts?.Cancel(); } catch { }
            try { _rebuildCts?.Dispose(); } catch { }
            _rebuildCts = null;
            // ★ P0-3：释放自动恢复订阅（TickHub 句柄），销毁的 Console 不再复检。
            StopAutoResumeWatch();
            ReleaseCapture("释放控制台");
            UninstallMouseHook();
            DetachOwnerWindow();
            _ = StopInputAsync();
            try
            {
                if (_ocx != null) _ocx.Disconnect();
            }
            catch { }
            try
            {
                if (_ax != null) { _host.Child = null; _ax.Dispose(); }
            }
            catch { }
            if (_freeRdpClose.IsCompleted) DisposeHost();
            else _ = DisposeHostAfterFreeRdpAsync();
            var ocx = _ocx;
            _ocx = null;
            if (ocx != null && System.Runtime.InteropServices.Marshal.IsComObject(ocx))
            {
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(ocx); } catch { }
            }
            _ax = null;
        }

        private void DisposeHost()
        {
            try { _host.Dispose(); } catch { }
        }

        private async Task DisposeHostAfterFreeRdpAsync()
        {
            try { await _freeRdpClose; }
            catch (Exception ex) { ApplicationLog.Write("RDP", $"FreeRDP 关闭异常 · {ex.GetType().Name}", Account?.UserName); }
            finally { DisposeHost(); }
        }
    }
}
