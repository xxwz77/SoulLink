using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Core;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Controls;

public sealed partial class RdpConsole
{
    private const string FreeRdpWakeSequenceProperty = "SoulLink.Dev.Rdp.WakeSequence.v1";
    private const string FreeRdpWakePhaseProperty = "SoulLink.Dev.Rdp.WakePhase.v1";
    private const string FreeRdpWakeReceivedProperty = "SoulLink.Dev.Rdp.WakeReceivedMs.v1";

    private IExperimentalRdpRenderClient? _freeRdp;
    private System.Windows.Forms.Panel? _freeRdpPanel;
    private CancellationTokenSource? _freeRdpConnect;
    private Task _freeRdpClose = Task.CompletedTask;
    private bool _freeRdpHostFullScreen;
    private bool _freeRdpHasCodecPreferences;

    internal bool UsesFreeRdp => _freeRdp != null;
    internal bool ClosingFreeRdp => !_freeRdpClose.IsCompleted;
    internal int FreeRdpEffectiveState => _freeRdp?.EffectiveState ?? 0;
    internal bool FreeRdpHasPresentedFrame => _freeRdp?.HasPresentedFrame == true;
    internal bool FreeRdpHasCodecPreferences => _freeRdp != null && _freeRdpHasCodecPreferences;
    internal string? FreeRdpReceivedGraphicsCodecs => _freeRdp?.ReceivedGraphicsCodecs;
    internal double? FreeRdpPresentedFramesPerSecond => _freeRdp?.PresentedFramesPerSecond;
    internal bool FreeRdpRequestsHardwareDecode => _freeRdp?.HardwareDecodeRequested == true;
    internal bool FreeRdpHasHardwareDecode => _freeRdp?.HardwareDecodeConfirmed == true;
    internal int FreeRdpBgiActivity => _freeRdp?.BgiActivity ?? 0;
    internal RdpRenderMode FreeRdpCurrentMode => _freeRdp?.CurrentMode ?? RdpRenderMode.Normal;
    internal bool FreeRdpWaitingToApplyStartupMode => _freeRdp?.WaitingToApplyStartupMode == true;
    internal bool FreeRdpLiveOverride => _freeRdp?.LiveOverride == true;
    internal RdpRemoteMaskSession.Status FreeRdpRemoteMaskStatus
        => _freeRdp?.RemoteMaskStatus ?? RdpRemoteMaskSession.Status.Off;
    internal event Action<RdpConsole>? FreeRdpStateChanged;

    internal void NotifyFreeRdpViewportClick() => _freeRdp?.NotifyViewportClick();

    internal async Task PrepareFreeRdpForBgiAsync(CancellationToken ct)
    {
        if (!ExperimentalModule.Enabled || _freeRdp is not { InputWindow: var window } client || window == 0 ||
            !AutoReady() || Read("SoulLink.Dev.Rdp.State.v1") is not (2 or 3 or 6 or 7)) return;

        ct.ThrowIfCancellationRequested();
        string? session = Account?.UserName;
        var elapsed = Stopwatch.StartNew();
        long baseline = Read(FreeRdpWakeSequenceProperty);
        bool maskWasVisible = client.RemoteMaskStatus is RdpRemoteMaskSession.Status.Visible or RdpRemoteMaskSession.Status.Removing;
        long removingSequence = -1;
        bool recovering = baseline > 0 && Read(FreeRdpWakePhaseProperty) == 1;
        if (!recovering)
        {
            // Existing FreeRDP control message. This only wakes rendering and does not send a click or request focus.
            client.NotifyViewportClick();
        }
        ApplicationLog.Write("RDP", recovering ? "BetterGI 启动前等待正在进行的画面恢复"
            : "BetterGI 启动前已请求恢复自动暂停画面", session);

        while (ReferenceEquals(client, _freeRdp) && client.InputWindow == window && AutoReady())
        {
            ct.ThrowIfCancellationRequested();
            long sequence = Read(FreeRdpWakeSequenceProperty);
            long phase = Read(FreeRdpWakePhaseProperty);
            long received = Read(FreeRdpWakeReceivedProperty);
            long flags = Read("SoulLink.Dev.Rdp.WakeFlags.v1");
            long renderState = Read("SoulLink.Dev.Rdp.State.v1");
            long removal = Read("SoulLink.Dev.Rdp.RemovalDiagnostics.v1");
            var mask = client.RemoteMaskStatus;
            if (sequence == Read(FreeRdpWakeSequenceProperty) && (sequence > baseline || recovering && sequence == baseline))
            {
                if (mask == RdpRemoteMaskSession.Status.Removing) removingSequence = sequence;
                // The remote desktop can accept focus as soon as the transport has
                // resumed and its mask is gone. A static desktop may produce its next
                // presentable frame only after the application window appears.
                const long resumeSent = 1, resumeFailed = 2, freshGraphics = 32;
                bool maskRemoved = mask == RdpRemoteMaskSession.Status.Off && (removingSequence == sequence ||
                    maskWasVisible && sequence == (recovering ? baseline : baseline + 1));
                const long observed = 1, confirmed = 2, transportPaused = 4;
                bool inputReady = renderState == 7 && maskRemoved && received > 0 &&
                    (removal & (observed | confirmed | transportPaused)) == (observed | confirmed) &&
                    (flags & (resumeSent | resumeFailed | freshGraphics)) == (resumeSent | freshGraphics);
                string? outcome = phase switch
                {
                    1 when inputReady => "传输已恢复且远端遮罩已撤销，继续确认 BetterGI 焦点",
                    2 when received > 0 => "新画面已显示",
                    5 when received > 0 => "后台已缓存新画面",
                    3 => "画面恢复超时",
                    4 => "画面恢复已取消",
                    _ => null
                };
                if (outcome != null)
                {
                    ApplicationLog.Write("RDP", $"BetterGI 启动前 RDP 唤醒 #{sequence} · {outcome} · {elapsed.ElapsedMilliseconds} ms", session);
                    return;
                }
            }
            if (!recovering && sequence == baseline && elapsed.ElapsedMilliseconds >= 1250)
            {
                ApplicationLog.Write("RDP", "BetterGI 启动前未收到新画面恢复请求回执", session);
                return;
            }
            await Task.Delay(100, ct);
        }

        ApplicationLog.Write("RDP", "BetterGI 启动前 RDP 画面连接或渲染模式已变更", session);

        bool AutoReady() => Read("SoulLink.Dev.Rdp.Ready.v1") == 1 &&
            Read("SoulLink.Dev.Rdp.Mode.v1") == (int)RdpRenderMode.Auto + 1;

        long Read(string property) => GetFreeRdpProperty(window, property).ToInt64();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetPropW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetFreeRdpProperty(nint window, string property);

    internal bool SetFreeRdpMode(RdpRenderMode mode) => _freeRdp?.SetMode(mode) == true;
    internal void SetFreeRdpTuning(int reducedFrameRate, int bgiIdleSeconds)
        => _freeRdp?.SetTuning(reducedFrameRate, bgiIdleSeconds);
    internal void SetFreeRdpInputIdleSeconds(int seconds) => _freeRdp?.SetInputIdleSeconds(seconds);

    internal bool ApplyKeyboardHookMode(int mode)
        => _freeRdp?.SetKeyboardHookMode(mode) ?? !IsConnected;

    internal void SetFreeRdpHostFullScreen(bool fullScreen)
    {
        _freeRdpHostFullScreen = fullScreen;
        _freeRdp?.SetHostFullScreen(fullScreen);
    }

    private bool FreeRdpCanReceiveFocus => !_disposed && IsVisible && _host.IsVisible
        && !_hostDisabled && !ShieldLocked && System.Windows.Window.GetWindow(this) is
            { IsActive: true, IsVisible: true, WindowState: not System.Windows.WindowState.Minimized };

    private bool FreeRdpHasKeyboardFocus()
    {
        // The embedded SDL window can own native focus even when WPF reports its window as inactive.
        if (_disposed || !IsVisible || !_host.IsVisible || _hostDisabled || ShieldLocked
            || _freeRdp is not { InputWindow: var inputWindow } || inputWindow == 0
            || System.Windows.Window.GetWindow(this) is not
                { IsVisible: true, WindowState: not System.Windows.WindowState.Minimized } window)
            return false;
        var owner = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        return new HotkeyWindows(owner, inputWindow).HasFocus(requireKeyboardFocus: true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out FreeRdpClientRect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref ScreenPoint point);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FreeRdpClientRect { public int Left, Top, Right, Bottom; }

    private static (int left, int top, int width, int height)? FreeRdpViewportScreenRect(nint input)
    {
        if (!GetClientRect(input, out var client)) return null;
        var topLeft = new ScreenPoint { X = client.Left, Y = client.Top };
        var bottomRight = new ScreenPoint { X = client.Right, Y = client.Bottom };
        if (!ClientToScreen(input, ref topLeft) || !ClientToScreen(input, ref bottomRight)) return null;
        var viewport = System.Drawing.Rectangle.FromLTRB(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
        viewport.Intersect(System.Windows.Forms.SystemInformation.VirtualScreen);
        return viewport.Width >= 4 && viewport.Height >= 4
            ? (viewport.Left, viewport.Top, viewport.Width, viewport.Height) : null;
    }

    internal static bool FreeRdpAvailableFor(Account? account)
        => FreeRdpEligibleFor(account) && ExperimentalModule.RenderFeature != null;

    internal static bool FreeRdpEligibleFor(Account? account)
    {
        if (account == null || !UsesLocalSession(account)) return false;

        string name = account.UserName.Trim();
        return name.Length > 0 && name.Equals(account.EffectiveRdpUserName, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(bool ok, string message)> ConnectFreeRdpAsync(Account account, AppSettings settings, int sessionId,
        ModuleMessaging.RdpTarget requestedTarget, Func<bool>? authorize, RdpSessionOperation.Session? expectedSession,
        CancellationToken reconnectToken)
    {
        if (_disposed) return (false, "画面已关闭。");
        if (_freeRdpConnect != null) return (false, "FreeRDP 正在连接。");
        var feature = ExperimentalModule.RenderFeature;
        if (feature == null) return (false, ExperimentalModule.FreeRdpUnavailableReason);
        var graphicsCodecMode = feature.HasCodecPreferences ? account.EffectiveRdpGraphicsCodecMode : RdpGraphicsCodecMode.Automatic;

        WorkingSetTrim.DeferFor(TimeSpan.FromSeconds(45));
        var elapsed = Stopwatch.StartNew();
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(reconnectToken);
        _freeRdpConnect = lifetime;
        IExperimentalRdpRenderClient? client = null;
        var reconnectLogin = reconnectToken.CanBeCanceled ? expectedSession : null;
        bool keepClient = false;
        string? passwordCipher = account.PasswordCipher;
        bool ConfigurationMatches() => !_disposed && account.PasswordCipher == passwordCipher
            && account.RdpBackend == RdpClientBackend.FreeRdp
            && ModuleMessaging.RdpTarget.From(account) == requestedTarget
            && QuickActionPlan.IsAuthorized(authorize) && FreeRdpAvailableFor(account)
            && ReferenceEquals(feature, ExperimentalModule.RenderFeature);
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            RdpSessionOperation.Session? disconnectTarget = null;
            if (reconnectLogin == null && account.RdpAutoDisconnect && sessionId > 0)
            {
                var target = RdpSessionOperation.FindConnectionTarget(requestedTarget.User, requestedTarget.Login,
                    requestedTarget.SessionId, sessionId, expectedSession);
                if (target.session is not { } verified)
                    return (false, target.error ?? "无法核实连接前要断开的 Windows 会话。");
                disconnectTarget = verified;
                sessionId = verified.Id;
            }
            string host = account.ResolveHost(sessionId,
                string.IsNullOrWhiteSpace(account.RdpHost) ? await RdpHostProbe.ProbeAsync(sessionId, null, lifetime.Token) : null);
            lifetime.Token.ThrowIfCancellationRequested();
            if (!RdpSessionOperation.IsLocalHost(host) || !ConfigurationMatches())
                return (false, "账号或连接配置已变更，请重新连接。");

            var password = await Task.Run(() => SecretBox.Unprotect(passwordCipher), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            if (!ConfigurationMatches())
                return (false, "账号或连接配置已变更，请重新连接。");
            if (string.IsNullOrEmpty(password) || password.Contains('\r') || password.Contains('\n'))
                return (false, "请在该用户的 RDP 设置中填写可用的登录密码。");

            long preparationMilliseconds = elapsed.ElapsedMilliseconds;
            client = feature.CreateRenderClient();
            bool HardwareDecodeSelected() => account.RdpH264HardwareDecode && feature.HasHardwareDecodeClient
                && graphicsCodecMode != RdpGraphicsCodecMode.NonAvc;
            bool hardwareDecode = HardwareDecodeSelected();
            _freeRdpHasCodecPreferences = feature.HasCodecPreferences;
            _freeRdp = client;
            client.SetHostFullScreen(_freeRdpHostFullScreen);
            client.StateChanged += OnFreeRdpStateChanged;
            var panel = new System.Windows.Forms.Panel
            {
                BackColor = System.Drawing.Color.Black,
                ImeMode = System.Windows.Forms.ImeMode.Disable,
                TabStop = false
            };
            _freeRdpPanel = panel;
            MountHostForCreation(updateLayout: false);
            _host.Child = panel;
            System.Windows.Input.InputMethod.SetIsInputMethodEnabled(_host, false);

            Account = account;
            _verifiedConnectedLogin = null;
            CurrentSessionId = sessionId;
            System.Threading.Interlocked.Increment(ref _connectionGeneration);
            SetStatus("正在连接 FreeRDP …");
            FreeRdpStateChanged?.Invoke(this);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
            lifetime.Token.ThrowIfCancellationRequested();
            if (!ConfigurationMatches())
                return (false, "账号或连接配置已变更，请重新连接。");
            if (disconnectTarget is { } sessionToDisconnect)
            {
                bool CanDisconnect() => !lifetime.IsCancellationRequested && account.RdpAutoDisconnect
                    && ConfigurationMatches() && AccountScope.Accounts().Any(current => ReferenceEquals(current, account));
                var (prepared, message) = RdpSessionOperation.Disconnect(sessionToDisconnect, CanDisconnect);
                ApplicationLog.Write("RDP", "FreeRDP 会话准备 · " + message, account.UserName);
                if (!prepared) return (false, message);
            }
            if (reconnectLogin != null)
            {
                var ready = await CheckReconnectAsync(requestedTarget, reconnectLogin,
                    RdpReconnectSession.Stage.Disconnected, ConfigurationMatches, lifetime.Token);
                if (ready.Session == null) return (false, ready.Refusal ?? RdpReconnectSession.Cancelled);
            }
            int width = account.RdpWidth > 0 ? account.RdpWidth : settings.RdpWidth;
            int height = account.RdpHeight > 0 ? account.RdpHeight : settings.RdpHeight;
            int depth = account.RdpColorDepth > 0 ? account.RdpColorDepth : settings.RdpColorDepth;
            var connection = new RdpRenderConnection(account, host, account.RdpPort is > 0 and <= 65535 ? account.RdpPort : 3389,
                account.EffectiveRdpUserName, password,
                Math.Clamp(width > 0 ? width : 1280, 200, 8192),
                Math.Clamp(height > 0 ? height : 720, 200, 8192),
                depth is 8 or 15 or 16 or 24 or 32 ? depth : 32,
                panel.Handle) { HardwareDecode = hardwareDecode, GraphicsCodecMode = graphicsCodecMode };
            ApplicationLog.Write("RDP", $"FreeRDP 宿主已准备 · 地址和凭据 {preparationMilliseconds} ms · 初始化视口 {elapsed.ElapsedMilliseconds - preparationMilliseconds} ms", account.UserName);
            bool connected = await client.ConnectAsync(connection, lifetime.Token);
            if (!connected || !ReferenceEquals(client, _freeRdp) || !ConfigurationMatches()
                || HardwareDecodeSelected() != hardwareDecode)
            {
                bool unconfirmedHardware = !connected && hardwareDecode && !client.HardwareDecodeConfirmed;
                if (unconfirmedHardware) return (false, "未确认 H.264 硬解。可检查 RDP 日志，或关闭硬解后重新连接。");
                return (false, "FreeRDP 没有完成连接，请检查账号配置后重连。");
            }

            if (reconnectLogin != null)
            {
                var verified = await CheckReconnectAsync(requestedTarget, reconnectLogin,
                    RdpReconnectSession.Stage.Active, () => ConfigurationMatches()
                        && ReferenceEquals(client, _freeRdp) && client.EffectiveState > 0, lifetime.Token);
                if (verified.Session == null) return (false, verified.Refusal ?? RdpReconnectSession.Cancelled);
                _verifiedConnectedLogin = verified.Session;
                CurrentSessionId = verified.Session.Id;
                LogReconnectSuccess(account, verified.Session);
            }
            else
            {
                var state = AccountStateCenter.Get(account.Id);
                if (state is { HasSession: true, SessionState: "Active" }) CurrentSessionId = state.SessionId;
            }
            _connectedTarget = requestedTarget;
            AttachOwnerWindow();
            UpdateHotkeyWindows();
            SetStatus("FreeRDP 已连接");
            ConnectionChanged?.Invoke(this, true);
            keepClient = true;
            _ = DeployInputAfterRdpConnectAsync(account, requestedTarget, disconnectTarget ?? expectedSession,
                observedSessionId: 0, () => ReferenceEquals(client, _freeRdp) && IsConnected && ConfigurationMatches());
            return (true, "FreeRDP 已连接。");
        }
        catch (OperationCanceledException)
        {
            return (false, "FreeRDP 连接已取消。");
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or
            System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
        {
            ApplicationLog.Write("RDP", $"FreeRDP 实验连接失败 · {ex.GetType().Name}", account.UserName);
            bool unconfirmedHardware = FreeRdpRequestsHardwareDecode && !FreeRdpHasHardwareDecode;
            if (unconfirmedHardware) return (false, "未确认 H.264 硬解。可检查 RDP 日志，或关闭硬解后重新连接。");
            return (false, "FreeRDP 未完成连接，请检查模块和账号配置。");
        }
        finally
        {
            if (!keepClient && client != null && ReferenceEquals(_freeRdp, client)) DisconnectFreeRdp();
            if (ReferenceEquals(_freeRdpConnect, lifetime)) _freeRdpConnect = null;
            lifetime.Dispose();
        }
    }

    private void OnFreeRdpStateChanged()
    {
        UpdateHotkeyWindows();
        FreeRdpStateChanged?.Invoke(this);
        if (FreeRdpEffectiveState == 0 && _freeRdpConnect == null)
        {
            DisconnectFreeRdp();
            SetStatus("FreeRDP 已断开");
        }
    }

    private bool DisconnectFreeRdp()
    {
        _freeRdpConnect?.Cancel();
        if (_freeRdp is not { } client) return _freeRdpConnect != null;

        _freeRdp = null;
        _freeRdpHasCodecPreferences = false;
        _verifiedConnectedLogin = null;
        UpdateHotkeyWindows();
        _connectedTarget = null;
        System.Threading.Interlocked.Increment(ref _connectionGeneration);
        client.StateChanged -= OnFreeRdpStateChanged;
        _freeRdpClose = CloseFreeRdpAsync(client, _freeRdpPanel);
        _freeRdpPanel = null;
        FreeRdpStateChanged?.Invoke(this);
        ConnectionChanged?.Invoke(this, false);
        return true;
    }

    private async Task CloseFreeRdpAsync(IExperimentalRdpRenderClient client, System.Windows.Forms.Panel? panel)
    {
        try { await client.CloseAsync(); }
        finally
        {
            if (!_disposed && panel != null && ReferenceEquals(_host.Child, panel))
            {
                _host.Child = null;
                _host.ClearValue(System.Windows.Input.InputMethod.IsInputMethodEnabledProperty);
            }
            panel?.Dispose();
        }
    }
}
