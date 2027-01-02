using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SoulLink.Services;

// Private, first-party composition seam; no existing one-shot ABI is registered here.
internal interface IVerifiedNativeTabPresentation
{
    NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact);
    IVerifiedNativeTabProvider Bind(SoulLinkNativeTarget exact, ContentControl presentation);
}

internal sealed class NativeTabLiveView : DockPanel, IAsyncDisposable
{
    private readonly TextBlock _status = new()
    {
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 8, 12, 8)
    };
    private readonly Button _passwordLogin = new()
    {
        Content = "普通登录…", HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(12, 0, 12, 8), Visibility = Visibility.Collapsed
    };
    private readonly NativeConnectionBar _connectionBar = new();
    private readonly ContentControl _view = new()
    {
        Visibility = Visibility.Collapsed,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly Border _inputProtectionBorder = new()
    {
        IsHitTestVisible = false,
        Focusable = false,
        SnapsToDevicePixels = true
    };
    private readonly Canvas _inputProtectionLayer=new(){IsHitTestVisible=false};
    private Rect _inputProtectionBounds=Rect.Empty;
    private readonly NativeTabLifecycle _lifecycle;
    private readonly bool _localDelivery;
    private readonly IDisposable _statusTick;
    private Window? _presentationWindow;
    private bool? _presentingLocally;
    private long _nextHiddenStatus;
    private readonly Func<int, RelayClient?>? _findCaptureRelay;
    private NativeTabLogoffCommand.Owner? _captureOwner;
    private Task<(bool Watching, bool Recording)?>? _captureProbe;
    private long _nextCaptureProbe, _captureExpiry;
    internal bool CaptureInUse { get; private set; }
    private readonly Func<bool> _current;
    private readonly Func<Task<NativeAuthorizationResult>>? _prepareManual;
    private readonly Action? _presentationChanged;
    private readonly Action? _pictureChanged;
    private (NativeTabState State,long Gen,bool Ready,bool Logoff,SameStreamSessionHint? Mask,uint Codecs)? _pictureReported;
    private (DevGraphicsMode Requested,DevActualGraphicsMode Effective,NativeTabFreezeState Freeze,bool RemoteSupported,
        DevNativeOutputState? RemoteOutput,bool SupportsLocalModes,bool ShowDetails,RdpAutoBgiStatus AutoBgi,
        bool AutoRemotePauseRequested,bool AutoTransportMaskPreferred,bool AutoPauseTargetUnavailable)? _presentationReported;
    private readonly Func<bool>? _keepFullScreenPicture;
    private readonly Func<int>? _inputIdleSeconds;
    private readonly Func<int>? _bgiIdleSeconds;
    private readonly Func<bool,Models.RdpPauseMaskOptions?>? _autoMaskStyle;
    private readonly Func<Models.RdpRenderMode>? _initialPictureSetting;
    private readonly NativeInitialPictureMode _initialPictureMode = new();
    private readonly Func<bool>? _showConnectionInfo, _freeLook;
    private readonly RdpAutoBgiIdle _autoBgiIdle = new();
    private NativeTabLogoffCommand.Owner? _autoBgiOwner;
    private RdpAutoBgiStatus _autoBgi;
    private bool _autoTransportMaskPreferred;
    private bool _autoPauseTargetUnavailable;
    private long _lastAutoInput;
    private sealed record WakeTakeover(INativeSelectedManualView View, long Generation, int Attempt,
        Window Window, long Started, bool FromPicture);
    private WakeTakeover? _wakeTakeover;
    private bool _waitingForWakeClickUp;
    private object? _remoteMaskInputOwner;
    private object? _autoMaskRemovalOwner;
    private bool _autoMaskRemovalNeedsRefresh;
    private object? _remoteMaskFrameOwner;
    private (bool FrontendOnly, Models.RdpPauseMaskOptions Appearance)? _remoteMaskFrameStyle;
    private RdpRemoteMaskSession.Marker? _remoteMaskFrameMarker;
    private long _remoteMaskFrameRepaintSentAt;
    private readonly NativeRemoteMaskFrameWindow _remoteMaskFrames = new();
#if NATIVE_A3_RETAINED_GPU
    private readonly NativePictureRecoveryWatch _pictureRecovery = new();
#endif
    private NativeAuthorizationResult? _prepareFailure;
    private bool _closed, _restarting;
    private (long Generation, long Until) _refreshRequested;

    internal NativeTabLiveView(IVerifiedNativeTabPresentation provider, NativeTabFence fence, SoulLinkNativeTarget exact,
        Func<bool> current, Func<bool> automatic, NativeTabIntent intent,
        Func<Task<NativeAuthorizationResult>>? prepareManual=null, Action? presentationChanged=null, Action? pictureChanged=null,
        Func<bool>? keepFullScreenPicture=null,Func<int>? inputIdleSeconds=null,Func<bool>? showConnectionInfo=null,
        Func<int>? bgiIdleSeconds=null,Func<bool,Models.RdpPauseMaskOptions?>? autoMaskStyle=null,
        Func<Models.RdpRenderMode>? initialPictureSetting=null, Func<bool>? freeLook=null,
        Func<int, RelayClient?>? findCaptureRelay=null,
        Func<SoulLinkNativeTarget, RdpSessionOperation.Session?, RdpReconnectSession.Stage, RdpReconnectSession.Review>? inspectWindowsReconnect=null,
        RdpSessionOperation.Session? expectedLogin=null)
    {
        _current = current;
        _localDelivery = exact.LocalDelivery;
        _prepareManual = prepareManual;
        _presentationChanged = presentationChanged;
        _pictureChanged=pictureChanged;
        _keepFullScreenPicture=keepFullScreenPicture;
        _inputIdleSeconds=inputIdleSeconds;
        _showConnectionInfo=showConnectionInfo;
        _freeLook=freeLook;
        _findCaptureRelay=findCaptureRelay;
        _bgiIdleSeconds=bgiIdleSeconds;
        _autoMaskStyle=autoMaskStyle;
        _initialPictureSetting=initialPictureSetting;
        _lifecycle = new(provider.Bind(exact, _view), fence, exact, current, automatic,
            inspectWindowsReconnect: inspectWindowsReconnect,
            startupQueue: App.StartupRdp,
            checkCurrentAsync: (check, token) => NativeRdpReadyCheck.IsCurrentAsync(Dispatcher, check, token));
        _status.SetResourceReference(StyleProperty, "Caption");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status,System.Windows.Automation.AutomationLiveSetting.Polite);
        SetDock(_status, Dock.Top);
        _passwordLogin.SetResourceReference(StyleProperty, "DesktopButton");
        _passwordLogin.Click += OnPasswordLoginClick;
        SetDock(_passwordLogin, Dock.Top);
        SetDock(_connectionBar, Dock.Top);
        Panel.SetZIndex(_connectionBar, 1);
        Background=Brushes.Transparent;
        Children.Add(_status);
        Children.Add(_passwordLogin);
        Children.Add(_connectionBar);
        // Reserve space for the stroke outside the picture, including for a
        // child HWND. Visibility of the overlay never resizes the picture.
        var pictureFrame = new Grid { ClipToBounds = true, UseLayoutRounding = true };
        pictureFrame.Children.Add(_view);
        _inputProtectionLayer.Children.Add(_inputProtectionBorder);
        pictureFrame.Children.Add(_inputProtectionLayer);
        Children.Add(pictureFrame);
        SetInputProtectionBorder(locked: false);
        AddHandler(Mouse.PreviewMouseDownEvent,new MouseButtonEventHandler((_,e)=>WakeAutoPicture(e)),true);
        AddHandler(Mouse.PreviewMouseUpEvent,new MouseButtonEventHandler((_,e)=>
        {
            if (!_waitingForWakeClickUp || e.ChangedButton!=MouseButton.Left) return;
            e.Handled=true;
            _waitingForWakeClickUp=false;
            UpdateStatus();
        }),true);
        MouseLeave+=(_,_)=>CancelWakeTakeover();
        IsVisibleChanged+=(_,_)=>{if (!IsVisible) CancelWakeTakeover();};
        AddHandler(Mouse.PreviewMouseWheelEvent,new MouseWheelEventHandler((_,e)=>WakeAutoPicture(e)),true);
        AddHandler(Keyboard.PreviewKeyDownEvent,new KeyEventHandler((_,e)=>WakeAutoPicture(e)),true);
        AddHandler(Mouse.PreviewMouseMoveEvent,new MouseEventHandler((_,_)=>ExtendAutoPicture()),true);

        Loaded += (_, _) =>
        {
            if (_closed) return;
            _presentationWindow = Window.GetWindow(this);
            if (_presentationWindow != null)
            {
                _presentationWindow.Activated += OnPresentationWindowChanged;
                _presentationWindow.StateChanged += OnPresentationWindowChanged;
            }
            UpdateStatus();
        };
        Unloaded += (_, _) => DetachPresentationWindow();
        _view.IsVisibleChanged += (_, _) =>
        {
            if (_view.Content is NativeRdpFrameViewport cpu) cpu.RefreshViewportClip();
            RefreshLocalPresentation(ReadPictureStatus().Ready);
        };
        _view.SizeChanged += (_, _) =>
        {
            if (_view.Content is NativeRdpFrameViewport) RefreshWindowClip();
        };
        LayoutUpdated += (_, _) =>
        {
            if (!IsVisible) return;
            // Read after layout so scaling, scrolling and fullscreen use the same bounds.
            var bounds = ReadVisiblePictureBounds(this);
            UpdateInputProtectionBounds(bounds);
            if (_connectionBar.IsVisible)
                _connectionBar.AlignToPicture(bounds, ActualWidth);
        };
        _lifecycle.TryStart(intent, expectedLogin: expectedLogin);
        UpdateStatus();
        // A collapsed ContentControl can stay unmounted for the entire connection.
        // The session owns idle checks and capture leases, not the visual tree.
        _statusTick = TickHub.RegisterVisualFrames(5, _ => TickStatus());
    }

    internal NativeTabStatus ReadStatus() => _lifecycle.ReadStatus();

    private sealed record OverviewPicture(long Generation, int Attempt, RdpViewStatus.Snapshot Snapshot);
    private volatile OverviewPicture? _overviewPicture;

    // Also read by background status consumers. Only consult the synchronized connection lifecycle.
    internal RdpViewStatus.Snapshot ReadConnectionStatus()
    {
        var (status, ready) = _lifecycle.ReadPictureStatus();
        if (ready && _overviewPicture is { } picture &&
            picture.Generation == status.Generation && picture.Attempt == status.Attempt)
            return picture.Snapshot;
        if (status.PictureRecovery != NativePictureRecoveryReason.None && status.State is
            NativeTabState.RetryWaiting or NativeTabState.CheckingPeer or NativeTabState.Authenticating)
            return new("recovering-picture");
        return status.State switch
        {
            NativeTabState.Offline or NativeTabState.CheckingPeer or NativeTabState.Authenticating
                or NativeTabState.RetryWaiting => new("connecting"),
            // A hidden tab can finish login before WPF loads its presentation controls.
            NativeTabState.Connected when ready => new("connected"),
            NativeTabState.PictureRecoveryStopped => new("restore-timeout"),
            _ => new("disconnected")
        };
    }
    internal (NativeTabStatus Status,bool Ready) ReadPictureStatus()
    {
        var (status,ready)=_lifecycle.ReadPictureStatus();
        return (status,ready && !_closed && _current() && _view.Content!=null);
    }
    internal bool IsReadOnlyGfx => _view.Content is NativeRdpFrameViewport {IsReadOnlyGfx:true};
    internal bool ShowsConnectionInfo => _connectionBar.IsVisible;
    internal void RefreshConnectionInfo() => UpdateStatus();
    internal Func<bool>? IsSelectedPicture { get; set; }
    internal Func<bool>? IsFullScreen { get; set; }
    internal Action? ToggleScreen { get; set; }

    internal RelayClient? FindLookRelay(NativeManualScope scope)
    {
        if (IsSelectedPicture?.Invoke()!=true || IsReadOnlyGfx || ReadRemoteMaskOwner() is not {} owner ||
            owner.Wire.TransportEpoch!=scope.Transport || owner.Wire.ShareEpoch!=scope.ShareEpoch ||
            owner.Wire.ShareId!=scope.ShareId || owner.Windows.Id!=owner.Wire.SessionId) return null;
        return _findCaptureRelay?.Invoke(owner.Windows.Id);
    }
    internal Button TilePresentationModeButton => _connectionBar.ModeButton;
    internal Button TileScaleButton => _connectionBar.ScaleButton;
    internal Button TileMaskButton => _connectionBar.MaskButton;
    internal Button ConnectionTakeoverButton => _connectionBar.TakeoverButton;
    internal bool ConnectionTakeoverRequestsRelease => _connectionBar.TakeoverRequestsRelease;
    internal bool IsPointerOverConnectionCommands => _connectionBar.Commands.IsMouseOver ||
        ConnectionTakeoverButton.IsMouseOver || _passwordLogin.IsMouseOver;
    internal NativeTabLogoffCommand.Owner? ReadNativeLogoffOwner()=>ReadPictureStatus().Ready?GetLogoffOwner():null;
    internal NativeTabLogoffCommand.Owner? ReadRemoteMaskOwner()=>ReadNativeLogoffOwner();
    private NativeTabLogoffCommand.Owner? GetLogoffOwner()=>
        (_view.Content as INativeSessionOwnerView)?.ReadSessionOwner();
    internal DevRdpRasterSize? ApplyGpuViewportFit(NativeRdpFit fit)
    {
#if NATIVE_A3_RETAINED_GPU
        if (_view.Content is NativeGpuTabViewport gpu)
        {
            gpu.ApplyFit(fit);
            return gpu.Raster;
        }
#endif
        return null;
    }

    internal Rect ReadVisiblePictureBounds(FrameworkElement relativeTo)
    {
        if(!_view.IsVisible)return Rect.Empty;
#if NATIVE_A3_RETAINED_GPU
        if(_view.Content is NativeGpuTabViewport gpu)return gpu.VisibleContentBounds(relativeTo);
#endif
        return _view.Content is NativeRdpFrameViewport frame?frame.VisibleContentBounds(relativeTo):Rect.Empty;
    }
    internal bool ReserveConfirmedLogoff(long generation,int attempt)=>_lifecycle.ReserveConfirmedLogoff(generation,attempt);
    internal bool CanReserveConfirmedLogoff(long generation,int attempt)=>_lifecycle.CanReserveConfirmedLogoff(generation,attempt);
    internal void ReleaseConfirmedLogoff(long generation, int attempt) => _lifecycle.ReleaseConfirmedLogoff(generation, attempt);

    internal INativeSelectedManualView? ManualView =>
        _view.IsVisible && _view.Content is FrameworkElement {Tag:INativeSelectedManualView manual} ? manual : null;

    internal void SetRemoteMaskInputBlocked(object owner, bool blocked)
    {
        if (blocked) _remoteMaskInputOwner = owner;
        else if (ReferenceEquals(_remoteMaskInputOwner, owner))
        {
            _remoteMaskInputOwner = null;
            if (ReferenceEquals(_autoMaskRemovalOwner, owner)) _autoMaskRemovalOwner = null;
        }
        else return;
        ApplyRemoteMaskInputGuard();
        ApplyRemoteMaskCapture();
    }

    private void ApplyRemoteMaskInputGuard()
    {
        if (_view.Content is FrameworkElement { Tag: NativeManualCaptureView manual })
            manual.SetRemoteMaskInputBlocked(_remoteMaskInputOwner != null);
    }

    internal void SetInputProtectionBorder(bool locked)
    {
        var (color, thickness) = RdpInputProtectionAppearance.Read(App.Config.Settings);
        var inset = new Thickness(thickness);
        bool changed=_view.Margin!=inset;
        if(changed)
        {
            _view.Margin = inset;
            _inputProtectionBorder.BorderThickness = inset;
        }
        if (!locked || thickness == 0)
        {
            if (_inputProtectionBorder.BorderBrush != null) _inputProtectionBorder.BorderBrush = null;
            UpdateInputProtectionBounds(Rect.Empty);
            return;
        }
        if(_inputProtectionBorder.BorderBrush is not SolidColorBrush current || current.Color!=color)
        {
            var brush=new SolidColorBrush(color);
            brush.Freeze();
            _inputProtectionBorder.BorderBrush=brush;
            changed=true;
        }
        if(changed)UpdateInputProtectionBounds(ReadVisiblePictureBounds(this));
    }

    // The shared picture bounds are expressed in this tab's coordinates.
    internal void UpdateInputProtectionBounds(Rect pictureBounds)
    {
        Rect next=Rect.Empty;
        if(!pictureBounds.IsEmpty && _inputProtectionBorder.BorderBrush!=null)
        {
            var local=TransformToVisual(_inputProtectionLayer).TransformBounds(pictureBounds);
            next=NativeRdpPictureGeometry.ProtectionOutline(local,_inputProtectionLayer.RenderSize,
                _inputProtectionBorder.BorderThickness.Left);
        }
        _inputProtectionBorder.Visibility=next.IsEmpty?Visibility.Collapsed:Visibility.Visible;
        if(_inputProtectionBounds==next)return;
        _inputProtectionBounds=next;
        if(next.IsEmpty)return;
        Canvas.SetLeft(_inputProtectionBorder,next.Left);
        Canvas.SetTop(_inputProtectionBorder,next.Top);
        _inputProtectionBorder.Width=next.Width;
        _inputProtectionBorder.Height=next.Height;
    }

    internal bool IsOpeningOrConnected => _restarting || _lifecycle.ReadStatus().State is
        NativeTabState.Offline or NativeTabState.CheckingPeer or NativeTabState.Authenticating or
        NativeTabState.Connected or NativeTabState.RetryWaiting;

    internal void RequestManualOpen()
    {
        if (!_closed && !_restarting && _current()) _lifecycle.TryStart(NativeTabIntent.Manual);
    }

    internal async Task ReconnectAsync()
    {
        if (_closed || _restarting || !_current()) return;
        if (_localDelivery && _lifecycle.ReadPictureStatus() is { Ready: true } picture)
        {
            _refreshRequested = (picture.Status.Generation, Environment.TickCount64 + 3000);
            SetPresentation(DevGraphicsMode.Normal);
            UpdateStatus();
            return;
        }
        await RestartAsync(NativeTabIntent.Reconnect);
    }

    private async void OnPasswordLoginClick(object sender, RoutedEventArgs e)
    {
        var state = _lifecycle.ReadStatus();
        if (!_localDelivery || _closed || _restarting || !_current() || !state.CanOfferPasswordLogin || state.ExistingLogin is not { } login) return;
        if (!Dialogs.ConfirmAction($"Windows 会话 {login.Id} 仍存在。普通登录可能创建另一个桌面，或打断其他客户端正在查看的同一桌面。若无法确认返回会话 {login.Id}，SoulLink 会关闭本次连接。",
            "尝试普通登录", "尝试登录")) return;
        if (_closed || _restarting || !_current() || _lifecycle.ReadStatus() != state) return;
        await RestartAsync(NativeTabIntent.PasswordLogin, login);
    }

    private async Task RestartAsync(NativeTabIntent intent, RdpSessionOperation.Session? passwordLogin = null)
    {
        _restarting = true;
        UpdateStatus();
        try
        {
#if NATIVE_A3_RETAINED_GPU
            if (!_localDelivery) (_view.Content as NativeGpuTabViewport)?.HideForDrain();
#endif
            // Local recovery never interrupts an attempt that may already own the original desktop.
            if ((_localDelivery ? !_lifecycle.IsRunning : await _lifecycle.StopAsync(TimeSpan.FromSeconds(3))) && !_closed && _current())
            {
                _prepareFailure=null;
                if(_prepareManual!=null &&
                    await _prepareManual() is {} result && result!=NativeAuthorizationResult.Ready)
                { _prepareFailure=result; return; }
                if(!_closed && _current())_lifecycle.TryStart(intent, passwordLogin);
            }
        }
        finally { _restarting = false; UpdateStatus(); }
    }

    private void TickStatus()
    {
        bool ready = ReadPictureStatus().Ready;
        if (!ready || LocalPresentationAvailable())
        {
            _nextHiddenStatus = 0;
            UpdateStatus();
            return;
        }

        long now = Environment.TickCount64;
        if (now >= _nextHiddenStatus)
        {
            _nextHiddenStatus = now + 1000;
            UpdateStatus();
            return;
        }

        // Keep visibility and capture leases responsive without rebuilding the
        // toolbar or querying graphics health on each hidden UI tick.
        RefreshCaptureDemand(ReadRemoteMaskOwner());
        RefreshLocalPresentation(ready);
    }

    private void UpdateStatus()
    {
        ApplyRemoteMaskInputGuard();
        var (s,ready)=ReadPictureStatus();
        if (ready)
            _initialPictureMode.Begin(s.Generation,s.Attempt,_initialPictureSetting?.Invoke()??Models.RdpRenderMode.Normal);
        var owner = ready ? GetLogoffOwner() : null;
        uint codecs=0;
#if NATIVE_A3_RETAINED_GPU
        if(ready)codecs=_view.Content switch
        {
            NativeGpuTabViewport hardware=>hardware.CodecMask,
            NativeRdpFrameViewport software=>software.CodecMask,
            _=>0u
        };
#endif
        var reported=(s.State,s.Generation,ready,owner!=null,owner?.Wire,codecs);
        if(_pictureReported!=reported)
        {
            _pictureReported=reported;
            _pictureChanged?.Invoke();
        }
        // The verified provider binds its complete, validated surface before publishing Connected.
        // Keep the same host through all transitions; hiding status must not rebuild the image.

#if NATIVE_A3_RETAINED_GPU
        var gpu=_view.Content as NativeGpuTabViewport;
        if (gpu!=null)
        {
            // A mounted render target is needed during connection. Its HWND is
            // empty until the native owner has verified the named account.
            _view.Visibility = Visibility.Visible;
        }
        else
#endif
        _view.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        if (ready && _initialPictureMode.Observe(HasInitialPresentedPicture(), Environment.TickCount64) is {} initial)
            SetPresentation(initial, explicitSelection: false);
        RefreshCaptureDemand(ready ? ReadRemoteMaskOwner() : null);
        RefreshRemoteMaskFrameCapture(ready);
        if(ready && _presentationReported?.Requested==DevGraphicsMode.Auto)RefreshAutoProtection();
        else
        {
            bool background=ready &&
#if NATIVE_A3_RETAINED_GPU
                (gpu?.MayPauseBackground ?? NativeTabPresentation.MayPauseBackground(_view));
#else
                NativeTabPresentation.MayPauseBackground(_view);
#endif
            if (!background) _autoBgiIdle.Reset();
            bool idle=background && ObserveBgiIdle(Environment.TickCount64).IdleElapsed;
#if NATIVE_A3_RETAINED_GPU
            if (gpu!=null) gpu.SetBackgroundIdle(idle);
            else
#endif
                NativeTabPresentation.SetBackgroundIdle(_view,idle);
        }
#if NATIVE_A3_RETAINED_GPU
        gpu?.SetManualPauseMaskReady(ready && _remoteMaskInputOwner==null);
#endif
        var presentation=ready?ReadPresentation():null;
        string overviewState = presentation?.OverviewState ?? "normal";
#if NATIVE_A3_RETAINED_GPU
        if (ready && gpu != null)
            overviewState = ObserveGpuPictureRecovery(s, gpu) ?? overviewState;
#endif
        string? label = presentation is { } shown && shown.OverviewState == overviewState ? shown.DisplayLabel : null;
        if (!ready)
            _overviewPicture = null;
        else if (_overviewPicture is not { } picture || picture.Generation != s.Generation ||
            picture.Attempt != s.Attempt || picture.Snapshot.State != overviewState ||
            picture.Snapshot.PresentationLabel != label)
        {
            _overviewPicture = new(s.Generation, s.Attempt, new(overviewState) { PresentationLabel = label });
            if (owner is { } exactOwner && presentation is { } graphics)
                ApplicationLog.Write("RDP",
                    $"画面状态 · {overviewState} · 模式 {graphics.Requested} · 传输 {graphics.RemoteOutput?.ToString() ?? "未提供"}",
                    exactOwner.Peer.Approval.Target.Profile);
        }
        bool waitingForFirst= presentation?.Freeze==NativeTabFreezeState.WaitingForFirst;
        bool wakeTimedOut = ready && overviewState == "restore-timeout";
        bool wakeRecovering = ready && overviewState == "recovering-picture";
        bool showDetails = ready && !waitingForFirst && _showConnectionInfo?.Invoke() != false;
        bool requestedRefresh = ready && _refreshRequested.Generation == s.Generation &&
            _refreshRequested.Until > Environment.TickCount64;
        _status.Visibility = !ready || waitingForFirst || wakeTimedOut || wakeRecovering || requestedRefresh
            ? Visibility.Visible : Visibility.Collapsed;
        _passwordLogin.Visibility = _localDelivery && !ready && !_restarting && s.CanOfferPasswordLogin
            ? Visibility.Visible : Visibility.Collapsed;
        _connectionBar.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
        AdvanceWakeTakeover(presentation);
        if (LocalPresentationAvailable())
        {
            var manual = ready ? ManualView : null;
            if (manual is NativeManualCaptureView active) active.Picture = this;
            var input = manual?.InspectManualInput() ?? NativeManualCondition.Unavailable;
            SetInputProtectionBorder(manual != null && !IsReadOnlyGfx && input != NativeManualCondition.Taken);
            if (showDetails) _connectionBar.Update(ConnectedGraphicsDescription(), IsReadOnlyGfx, input, NeedsAutoWake(presentation), manual is NativeManualCaptureView { Looking:true } || _freeLook?.Invoke()==true);
        }
        (DevGraphicsMode,DevActualGraphicsMode,NativeTabFreezeState,bool,DevNativeOutputState?,bool,bool,
            RdpAutoBgiStatus,bool,bool,bool)? signature=presentation is {} state
            ?(state.Requested,state.Effective,state.Freeze,state.RemotePauseSupported,state.RemoteOutput,state.SupportsLocalModes,
                showDetails,state.AutoBgi,state.AutoRemotePauseRequested,state.AutoTransportMaskPreferred,
                state.AutoPauseTargetUnavailable):null;
        if(_presentationReported!=signature)
        {
            if (presentation is { AutoPauseTargetUnavailable: true } &&
                _presentationReported is not { AutoPauseTargetUnavailable: true } &&
                owner is { } login)
                ApplicationLog.Write("RDP", "无法确认 BetterGI 空闲或已退出，保持本地停绘，未请求远端停传。",
                    login.Peer.Approval.Target.Profile);
            _presentationReported=signature;
            _presentationChanged?.Invoke();
        }
        if(waitingForFirst)
        {
            _status.Text="等待首帧；切回正常、降帧或自动可显示画面。连接保持。";
            return;
        }
        if (wakeTimedOut)
        {
            _status.Text = _localDelivery ? "尚未收到新画面，原连接仍在。可点「重连画面」恢复正常显示模式。"
                : "尚未收到恢复后的新画面，可重连当前画面。";
            return;
        }
        if (wakeRecovering)
        {
            _status.Text = "正在自动恢复画面，核对并释放原连接后重连…";
            return;
        }
        if (ready)
        {
            if (requestedRefresh) _status.Text = "正在使用原连接，已请求正常显示模式。";
            return;
        }

        string detail = _prepareFailure switch
        {
            NativeAuthorizationResult.ListenerUnavailable => "无法核验本机 Windows RDP 监听器及其证书，没有重连。",
            NativeAuthorizationResult.BindingUnavailable => "无法读取或保存此账号的本机连接记录，没有重连。",
            NativeAuthorizationResult.Unavailable => "无法使用当前账号的连接配置，没有重连。",
            _ => s.State switch
            {
                NativeTabState.Offline => "正在准备连接…",
                NativeTabState.CheckingPeer or NativeTabState.Authenticating when s.PictureRecovery != NativePictureRecoveryReason.None
                    => "正在自动恢复画面，等待新连接的首帧…",
                NativeTabState.CheckingPeer => "正在核验 RDP 对端…",
                NativeTabState.Authenticating => "正在登录并等待首帧…",
                NativeTabState.Connected => "正在等待完整画面…",
                NativeTabState.RetryWaiting when s.PictureRecovery != NativePictureRecoveryReason.None =>
                    $"画面恢复超时或呈现失败，{s.Delay.TotalSeconds:0} 秒后自动重连（第 {s.Attempt + 1} 次连接）。",
                NativeTabState.RetryWaiting => $"连接未完成，等待 {s.Delay.TotalSeconds:0} 秒后排队重试（第 {s.Attempt + 1} 次连接）。",
                NativeTabState.TargetChanged => "账号或连接设置已变化，已断开。",
                NativeTabState.NeedsTargetApproval => "无法核验当前 RDP 连接配置。请检查账号设置。",
                NativeTabState.PeerRejected => "RDP 对端核验失败，未连接。",
                _ when NativeRdpInitialNegotiation.ReadMessage(s.State) is { } negotiation => negotiation,
                NativeTabState.SavedCredentialUnavailable => "未找到此账号的保存凭据。",
                NativeTabState.AuthenticationRejected => "保存凭据未通过，未重复尝试。",
                NativeTabState.GraphicsDiagnosticComplete => "图形诊断已结束。重新连接可恢复普通画面。",
                _ when s.ReconnectRefusal is { } refusal => refusal,
                NativeTabState.GraphicsCandidateUnavailable => "当前连接没有可用的图形模式。",
                NativeTabState.PictureRecoveryStopped => "未能确认新画面，自动恢复已停止。可手动重连当前画面。",
                NativeTabState.SizeMismatch => "未确认远端画面尺寸与账号设置一致，未显示画面。",
                NativeTabState.AccountBusy => "此账号上一条连接尚未关闭。",
                NativeTabState.Cancelled or NativeTabState.Stopped => "已断开。",
                NativeTabState.Failed when s.Attempt >= 4 => "已达到重试上限。",
                _ => "SoulLink RDP 未连接。"
            }
        };
        if (_status.Text != detail) _status.Text = detail;
    }

#if NATIVE_A3_RETAINED_GPU
    private string? ObserveGpuPictureRecovery(NativeTabStatus status, NativeGpuTabViewport gpu)
    {
        var evidence = gpu.ReadPictureHealth();
        long now = Environment.TickCount64;
        var output = gpu.RemoteOutput?.State;
        bool expected = evidence.NamedLoginObserved && !evidence.Faulted && ExpectsGpuPicture(gpu, now);
        if (_pictureRecovery.Observe(status, evidence.PresentationStamp, evidence.PresentedStamp, evidence.PresentedSequence,
            expected, output == DevNativeOutputState.SuppressWritten, output == DevNativeOutputState.ResumeWritten, now))
        {
            if (_localDelivery)
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    var (current, ready) = ReadPictureStatus();
                    if (ready && current.Generation == status.Generation && current.Attempt == status.Attempt &&
                        ReferenceEquals(_view.Content, gpu)) SetPresentation(DevGraphicsMode.Normal);
                }, DispatcherPriority.Background);
            }
            else _lifecycle.RequestWakeRecovery(status.Generation, status.Attempt, () => Dispatcher.Invoke(() =>
            {
                var latest = gpu.ReadPictureHealth();
                return _current() && ExpectsGpuPicture(gpu, Environment.TickCount64) && !latest.Faulted &&
                    latest.PresentationStamp == evidence.PresentationStamp &&
                    (latest.PresentedStamp != evidence.PresentationStamp || latest.PresentedSequence <= evidence.PresentedSequence);
            }, DispatcherPriority.Send, System.Threading.CancellationToken.None, TimeSpan.FromSeconds(2)));
        }
        if (_pictureRecovery.IsWaiting(status, evidence.PresentationStamp)) return "restoring";
        if (!_pictureRecovery.TimedOut(status, evidence.PresentationStamp)) return null;
        return _lifecycle.WakeRecoveryPending(status.Generation, status.Attempt) ? "recovering-picture" : "restore-timeout";
    }

    private bool ExpectsGpuPicture(NativeGpuTabViewport gpu, long now) =>
        !_closed && !_restarting && IsVisible && _view.IsVisible && ReferenceEquals(_view.Content, gpu) &&
        Window.GetWindow(this) is { WindowState: not WindowState.Minimized } &&
        gpu.RemoteMaskCaptureDeadline <= now && !_remoteMaskFrames.ConcealUnconfirmed;
#endif

    internal void RefreshWindowClip()
    {
        if (_view.Content is NativeRdpFrameViewport cpu)
        {
            bool wasClipped = cpu.IsFullyClipped;
            cpu.RefreshViewportClip();
            if (wasClipped != cpu.IsFullyClipped) RefreshLocalPresentation(ReadPictureStatus().Ready);
        }
#if NATIVE_A3_RETAINED_GPU
        if(_view.Content is NativeGpuTabViewport gpu)gpu.RefreshWindowClip();
#endif
    }

    internal string? ReadGraphicsDescription()
    {
        return ReadPictureStatus().Ready ? ConnectedGraphicsDescription() : null;
    }

    private string ConnectedGraphicsDescription()
    {
#if NATIVE_A3_RETAINED_GPU
        var policy=SoulLinkRdpModule.Active as Plugins.ISoulLinkRdpDevicePolicy;
        if(_view.Content is NativeGpuTabViewport gpu)
            return policy?.DescribeGraphics(gpu.AdapterName,gpu.CodecMask) ?? $"GPU 画面 · {gpu.AdapterName} · {gpu.ActiveCodecs}";
        if(_view.Content is NativeRdpFrameViewport { IsCpuGfx:true } cpu && policy!=null && cpu.CodecMask!=0)
            return policy.DescribeGraphics(null,cpu.CodecMask);
#endif
        if(_view.Content is NativeRdpFrameViewport { IsCpuGfx:true })return "CPU · GFX 软件解码";
        return IsReadOnlyGfx?"CPU · GFX 软件解码（诊断）":"CPU · 兼容位图";
    }

    internal NativeTabPresentationStatus? ReadPresentation()
    {
        if(!ReadPictureStatus().Ready)return null;
        var state = ReadRendererPresentation();
        if (state is { Requested: DevGraphicsMode.Auto } automatic)
            state = automatic with { AutoBgi = _autoBgi, AutoTransportMaskPreferred = _autoTransportMaskPreferred,
                AutoPauseTargetUnavailable = _autoPauseTargetUnavailable };
        if (state is { Requested: DevGraphicsMode.Auto or DevGraphicsMode.Hidden } paused &&
            _remoteMaskFrameOwner != null && (_remoteMaskFrames.State == NativeRemoteMaskFrameState.Waiting ||
                paused.Freeze == NativeTabFreezeState.Settling))
            return paused with { Freeze = NativeTabFreezeState.AwaitingMaskFrame };
        return state;
    }

    private NativeTabPresentationStatus? ReadRendererPresentation()
    {
#if NATIVE_A3_RETAINED_GPU
        if(_view.Content is NativeGpuTabViewport gpu)
        {
            var output=gpu.RemoteOutput;
            var effective=output?.State==DevNativeOutputState.ResumeWritten ? DevActualGraphicsMode.AwaitingRemoteResume :
                gpu.PresentationStamp<=0 ? DevActualGraphicsMode.Hidden :
                gpu.ReducedApplied ? DevActualGraphicsMode.Reduced : DevActualGraphicsMode.Normal;
            bool supportsRemote=output is { } evidence &&
                evidence.Capabilities.HasFlag(DevNativeOutputCapability.Suppress);
            return new(gpu.GraphicsMode,effective,supportsRemote,gpu.SupportsReduced?DevGraphicsModePolicy.ReducedInterval:TimeSpan.Zero,
                0,null,0,gpu.FreezeState,output?.State,SupportsReduced:gpu.SupportsReduced,
                AutoRemotePauseRequested:gpu.AutomaticRemotePauseRequested);
        }
#endif
        return NativeTabPresentation.TryRead(_view);
    }

    private bool HasInitialPresentedPicture()
    {
#if NATIVE_A3_RETAINED_GPU
        if (_view.Content is NativeGpuTabViewport) return true; // The retained GPU provider publishes Connected only after Present.
#endif
        if (_initialPictureMode.PendingAuto && _view.Content is NativeRdpFrameViewport cpu &&
            NativeTabPresentation.TryRead(_view) is { PaintedFrames: 0 } && !LocalPresentationAvailable())
            cpu.CommitInitialFrame?.Invoke();
        return NativeTabPresentation.TryRead(_view) is { PaintedFrames: > 0 };
    }

    internal NativeTabPresentationStatus? SetPresentation(DevGraphicsMode requested, bool explicitSelection = true)
    {
        if(ReadPresentation() is not { } state || !state.SupportsMode(requested))return null;
        if (explicitSelection) _initialPictureMode.Cancel();
        if (state.Requested != requested)
        {
            ClearRemoteMaskFrame();
            _autoMaskRemovalOwner = null;
            _autoMaskRemovalNeedsRefresh = false;
        }
        if(requested==DevGraphicsMode.Auto && state.Requested!=requested)
        {
            _lastAutoInput=Environment.TickCount64;
            _autoBgiIdle.Reset();
            _autoBgiOwner=null;
            RefreshAutoProtection();
        }
#if NATIVE_A3_RETAINED_GPU
        if(_view.Content is NativeGpuTabViewport gpu)
        {
            gpu.SetGraphicsMode(requested);
            UpdateStatus();
            return ReadPresentation();
        }
#endif
        var result=NativeTabPresentation.TrySet(_view,requested);
        UpdateStatus();
        return result;
    }

    private void WakeAutoPicture(InputEventArgs input)
    {
        if (input is KeyEventArgs keyboard)
        {
            var key = keyboard.Key == Key.System ? keyboard.SystemKey : keyboard.Key;
            if (key is Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin ||
                key == Key.Tab && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;
        }
        if (input is MouseEventArgs ? IsPointerOverConnectionCommands :
            _connectionBar.Commands.IsKeyboardFocusWithin || ConnectionTakeoverButton.IsKeyboardFocusWithin ||
            _passwordLogin.IsKeyboardFocusWithin) return;
        if(_presentationReported?.Requested!=DevGraphicsMode.Auto || !_view.IsVisible || !_view.IsEnabled)return;
        if(NeedsAutoWake(ReadPresentation()) || _remoteMaskInputOwner!=null)
        {
            input.Handled=true;
            if(input is MouseButtonEventArgs {ChangedButton:MouseButton.Left} click &&
                ReadWakePictureBounds().Contains(click.GetPosition(this))) QueueWakeTakeover(true);
        }
        RecordAutoInput();
    }

    private static bool NeedsAutoWake(NativeTabPresentationStatus? presentation) =>
        presentation is { Requested: DevGraphicsMode.Auto, Freeze: NativeTabFreezeState.Settling or NativeTabFreezeState.Retained or
            NativeTabFreezeState.WaitingForFirst or NativeTabFreezeState.Resuming or NativeTabFreezeState.AwaitingMaskFrame };

    private Rect ReadWakePictureBounds() => _remoteMaskFrames.ConcealUnconfirmed
        ? NativeRdpPictureGeometry.VisibleBounds(_view, this, new Rect(_view.RenderSize)) : ReadVisiblePictureBounds(this);

    internal void RequestConnectionTakeover(bool release)
    {
        if (!ReadPictureStatus().Ready || IsReadOnlyGfx || !_view.IsEnabled) return;
        if (release) CancelWakeTakeover();
        if (!release && ReadPresentation() is { Requested: DevGraphicsMode.Auto } current &&
            (NeedsAutoWake(current) || _remoteMaskInputOwner!=null))
        {
            QueueWakeTakeover(false);
            RecordAutoInput();
            return;
        }
        if (ManualView is { } view && (view.InspectManualInput() switch
            {
                NativeManualCondition.Taken or NativeManualCondition.Unlocking => release,
                NativeManualCondition.Locked => !release,
                _ => false
            })) view.ClickTakeover();
        UpdateStatus();
    }

    private void QueueWakeTakeover(bool fromPicture)
    {
        CancelWakeTakeover();
        var (status,ready)=ReadPictureStatus();
        if (!ready || IsReadOnlyGfx || ManualView is not {} view ||
            Window.GetWindow(this) is not {IsActive:true} window) return;
        _wakeTakeover=new(view,status.Generation,status.Attempt,window,Environment.TickCount64,fromPicture);
        _waitingForWakeClickUp=fromPicture;
        window.Deactivated+=OnWakeWindowDeactivated;
    }

    private void OnWakeWindowDeactivated(object? sender,EventArgs args)=>CancelWakeTakeover();

    private void CancelWakeTakeover()
    {
        if (_wakeTakeover is {} request) request.Window.Deactivated-=OnWakeWindowDeactivated;
        _wakeTakeover=null;
        _waitingForWakeClickUp=false;
    }

    private void AdvanceWakeTakeover(NativeTabPresentationStatus? presentation)
    {
        if (_wakeTakeover is not {} request) return;
        var (status,ready)=ReadPictureStatus();
        if (!ready || !IsVisible || !_view.IsEnabled || !request.Window.IsActive ||
            !ReferenceEquals(request.View,ManualView) || status.Generation!=request.Generation ||
            status.Attempt!=request.Attempt || presentation?.Requested!=DevGraphicsMode.Auto ||
            Environment.TickCount64-request.Started>10000 ||
            request.FromPicture && !ReadWakePictureBounds().Contains(Mouse.GetPosition(this)))
        {
            CancelWakeTakeover();
            return;
        }
        if (_waitingForWakeClickUp || NeedsAutoWake(presentation) || _remoteMaskInputOwner!=null) return;
        var input=request.View.InspectManualInput();
        if (input==NativeManualCondition.Unavailable) return;
        CancelWakeTakeover();
        if (input==NativeManualCondition.Locked) request.View.ClickTakeover();
    }

    private void RecordAutoInput()
    {
        _lastAutoInput=Environment.TickCount64;
        RefreshAutoProtection();
        UpdateStatus();
    }

    private void ExtendAutoPicture()
    {
        if(!IsPointerOverConnectionCommands && _view.IsVisible && _view.IsEnabled &&
            _presentationReported is {Requested:DevGraphicsMode.Auto,Freeze:NativeTabFreezeState.None})
            _lastAutoInput=Environment.TickCount64;
    }

    private RdpAutoBgiStatus ObserveBgiIdle(long now)
    {
        var login=ReadRemoteMaskOwner();
        if (_autoBgiOwner != login)
        {
            _autoBgiIdle.Reset();
            _autoBgiOwner=login;
        }
        var activity=login is {} verified
            ? BgiRuntimeStatus.LocalRdpExecutionActivity(verified.Peer.Approval.Target.AccountId,
                verified.Peer.Approval.Target.Profile, verified.Windows.Id, verified.Windows.LogonTime)
            : BgiRuntimeStatus.Activity.Unknown;
        int bgiIdleSeconds=_bgiIdleSeconds?.Invoke()??Models.Account.DefaultRdpBgiIdleSeconds;
        bool workerActive=login is {} bound && RdpSessionWork.Active(new(bound.Peer.Approval.Target.AccountId,
            bound.Windows.Id, bound.Windows.LogonTime));
        var bgi=_autoBgiIdle.Observe(activity,now,bgiIdleSeconds,workerActive);
        if (bgi != _autoBgi && login is {} observed)
            ApplicationLog.Write("RDP", bgi.WorkerActive ? "会话任务执行中，保持远端传输，沿用本地画面和遮罩设置" :
                $"SoulLink RDP 自动判定 · BetterGI {bgi.Activity} · " +
                $"空闲阈值 {bgiIdleSeconds} 秒 · {(bgi.IdleElapsed ? "已达到" : "未达到")}", observed.Peer.Approval.Target.Profile);
        _autoBgi=bgi;
        return bgi;
    }

    private void RefreshAutoProtection()
    {
        if(!_view.IsEnabled)return;
        long now = Environment.TickCount64;
        // Captured keystrokes are consumed by the hook before WPF PreviewKeyDown.
        if (ManualView is NativeManualCaptureView capture)
            _lastAutoInput = Math.Max(_lastAutoInput, capture.LastKeyboardInputAt);
        if (_autoMaskRemovalNeedsRefresh)
        {
            _lastAutoInput = now;
            _autoMaskRemovalNeedsRefresh = _autoMaskRemovalOwner != null;
        }
        var bgi=ObserveBgiIdle(now);
        bool keep=RdpAutoBgiIdle.KeepPicture(_keepFullScreenPicture?.Invoke()==true,now,_lastAutoInput,
            _inputIdleSeconds?.Invoke()??Models.Account.DefaultRdpInputIdleSeconds);
#if NATIVE_A3_RETAINED_GPU
        if (_view.IsVisible && _view.Content is NativeGpuTabViewport recovering)
            keep |= _pictureRecovery.IsWaiting(_lifecycle.ReadStatus(), recovering.PresentationStamp);
#endif
        bool eligibleForTransportMask = ReadRendererPresentation()?.RemotePauseSupported == true &&
            RdpAutoBgiIdle.MayRequestRemotePause(keep, bgi, maskSettled: true);
        // The transport checks fresh, same-login process absence or an exact idle reply.
        _autoPauseTargetUnavailable = eligibleForTransportMask && (_autoBgiOwner is not { } exact ||
            BgiRuntimeStatus.ReadRemotePauseCandidate(exact.Peer.Approval.Target.AccountId,
                exact.Peer.Approval.Target.Profile, exact.Windows, allowAbsent:true) == null);
        _autoTransportMaskPreferred = eligibleForTransportMask && !_autoPauseTargetUnavailable;
        var transportStyle=_autoTransportMaskPreferred ? _autoMaskStyle?.Invoke(false) : null;
        bool maskSettled=transportStyle is {} desired
            ? (_remoteMaskFrames.State == NativeRemoteMaskFrameState.Presented ||
                _remoteMaskFrames.ReadyForBackgroundPause) && _remoteMaskFrameStyle == (false, desired)
            : _remoteMaskInputOwner==null;
        bool requestRemotePause=_autoTransportMaskPreferred && maskSettled;
#if NATIVE_A3_RETAINED_GPU
        if(_view.Content is NativeGpuTabViewport gpu)
            gpu.SetAutoProtection(keep,requestRemotePause);
        else
#endif
        {
            NativeTabPresentation.SetAutoProtection(_view,keep,requestRemotePause);
        }
        if (keep) ClearRemoteMaskFrame();
    }

    internal void RefreshAfterAutomaticMaskDisabled(object owner)
    {
        if (ReadPresentation() is not { Requested: DevGraphicsMode.Auto } ||
            !ReferenceEquals(_remoteMaskInputOwner, owner)) return;
        _autoMaskRemovalOwner = owner;
        _autoMaskRemovalNeedsRefresh = true;
        RefreshAutoProtection();
    }

    internal void PrepareRemoteMaskFrame(object owner,bool frontendOnly,Models.RdpPauseMaskOptions style)
    {
        if (!ReadPictureStatus().Ready) return;
        // A replacement helper must earn a new frame, even if its marker nonce happens to repeat.
        ClearRemoteMaskFrame();
        _remoteMaskFrameOwner = owner;
        _remoteMaskFrameStyle = (frontendOnly, style);
        _remoteMaskFrames.Begin(Environment.TickCount64, ForegroundMaskTarget());
        ApplyRemoteMaskCapture();
    }

    internal NativeRemoteMaskFrameState TrackRemoteMaskFrame(object owner, bool waitingOrVisible,
        RdpRemoteMaskSession.Marker? marker, long repaintSentAt = 0)
    {
        if (!waitingOrVisible)
        {
            if (ReferenceEquals(_remoteMaskFrameOwner, owner)) ClearRemoteMaskFrame();
            return NativeRemoteMaskFrameState.Off;
        }
        long now = Environment.TickCount64;
        if (!ReferenceEquals(_remoteMaskFrameOwner, owner))
        {
            ClearRemoteMaskFrame();
            _remoteMaskFrameOwner = owner;
            _remoteMaskFrames.Begin(now, ForegroundMaskTarget());
        }
        if (_remoteMaskFrameMarker != marker)
        {
            _remoteMaskFrameMarker = marker;
            _remoteMaskFrames.ChangeMarker(now, marker != null);
            ApplyRemoteMaskCapture();
        }
        _remoteMaskFrameRepaintSentAt = repaintSentAt;
        RefreshRemoteMaskFrameCapture(ReadPictureStatus().Ready);
        return _remoteMaskFrames.State;
    }

    internal long? RemoteMaskFrameRepaintNotBefore(object owner)
    {
        if (!ReferenceEquals(_remoteMaskFrameOwner, owner) ||
            !_remoteMaskFrames.CanRequestRepaint(Environment.TickCount64, _remoteMaskFrameRepaintSentAt)) return null;
        if (_view.Content is NativeRdpFrameViewport cpu) return cpu.RemoteMaskFrame.Presented ? null : _remoteMaskFrames.Started;
#if NATIVE_A3_RETAINED_GPU
        if (_view.Content is NativeGpuTabViewport) return _remoteMaskFrames.Started;
#endif
        return null;
    }

    private bool LocalPresentationAvailable() => NativeRdpWindowVisibility.CanPresent(_view);

    private void OnPresentationWindowChanged(object? sender, EventArgs args)
    {
        if (_closed || sender is not Window owner) return;
        NativeRdpWindowVisibility.Invalidate(owner);
        RefreshLocalPresentation(ReadPictureStatus().Ready);
    }

    private void DetachPresentationWindow()
    {
        if (_presentationWindow is not { } owner) return;
        owner.Activated -= OnPresentationWindowChanged;
        owner.StateChanged -= OnPresentationWindowChanged;
        _presentationWindow = null;
    }

    private void RefreshCaptureDemand(NativeTabLogoffCommand.Owner? login)
    {
        if (_captureOwner != login)
        {
            _captureOwner = login;
            _captureProbe = null;
            _captureExpiry = _nextCaptureProbe = 0;
        }
        long now = Environment.TickCount64;
        if (_captureProbe is { IsCompleted: true } probe)
        {
            if (probe.IsCompletedSuccessfully && probe.Result is { } capture)
                _captureExpiry = capture.Watching || capture.Recording ? now + 5000 : 0;
            _captureProbe = null;
        }
        if (login is { } exact && _captureProbe == null && now >= _nextCaptureProbe && _findCaptureRelay is { } find)
        {
            var accountId = exact.Peer.Approval.Target.AccountId;
            int sessionId = exact.Windows.Id;
            _nextCaptureProbe = now + 1000;
            _captureProbe = Task.Run(async () => find(sessionId) is { } relay
                ? await RdpLiveDemand.ReadCaptureAsync(relay, sessionId).ConfigureAwait(false) : null);
        }
        bool active = login is { } current &&
            (now < _captureExpiry || RdpLiveDemand.HasViewers(current.Peer.Approval.Target.AccountId, current.Windows.Id));
#if NATIVE_A3_RETAINED_GPU
        if (_view.Content is NativeGpuTabViewport gpu) gpu.SetCaptureInUse(active);
        else
#endif
            NativeTabPresentation.SetCaptureInUse(_view, active);
        if (CaptureInUse == active) return;
        CaptureInUse = active;
        ApplicationLog.Write("RDP", active ? "正在观看或录像，申请撤除远端遮罩并恢复远端出图"
            : "观看或录像结束，恢复所选遮罩策略", login?.Peer.Approval.Target.Profile);
        _presentationChanged?.Invoke();
    }

    private bool ForegroundMaskTarget() => LocalPresentationAvailable() && Window.GetWindow(this) is { IsActive: true };

    private void RefreshRemoteMaskFrameCapture(bool ready)
    {
        bool visible = ready && LocalPresentationAvailable();
        if (!ready) ClearRemoteMaskFrame();
        else if (_remoteMaskFrameOwner != null)
        {
            long now = Environment.TickCount64;
            bool restarted = _remoteMaskFrames.ObserveVisibility(now, visible && Window.GetWindow(this) is { IsActive: true });
            bool presented = _view.Content is NativeRdpFrameViewport frame && frame.RemoteMaskFrame.Presented;
#if NATIVE_A3_RETAINED_GPU
            // The pinned renderer exposes new exact-stream commits, but has no GPU pixel readback ABI.
            if (_view.Content is NativeGpuTabViewport gpu)
            {
                presented = !restarted && _remoteMaskFrames.ConfirmsGpuFrame(now, _remoteMaskFrameRepaintSentAt,
                    gpu.LastRemoteMaskFrameAt(_remoteMaskFrames.Deadline));
            }
#endif
            _remoteMaskFrames.ObserveFrame(now, presented);
            ApplyRemoteMaskCapture();
        }
        RefreshLocalPresentation(ready);
    }

    private void RefreshLocalPresentation(bool ready)
    {
        if (_closed) return;
        bool visible = ready && LocalPresentationAvailable();
#if NATIVE_A3_RETAINED_GPU
        if (_view.Content is NativeGpuTabViewport renderer)
            renderer.SetLocalPresentationAvailable(visible || !ready);
        else
#endif
            NativeTabPresentation.SetViewportVisible(_view, visible);
        if (!ready || _presentingLocally == visible) return;
        _presentingLocally = visible;
        if (ReadRemoteMaskOwner() is { } login)
            ApplicationLog.Write("RDP", visible ? "本机画面可见，允许出图" : "本机画面不可见，停止后台画面复制与呈现",
                login.Peer.Approval.Target.Profile);
    }

    private void ClearRemoteMaskFrame()
    {
        if (_remoteMaskFrameOwner == null) return;
        _remoteMaskFrameOwner = null;
        _remoteMaskFrameStyle = null;
        _remoteMaskFrameMarker = null;
        _remoteMaskFrames.Reset();
        _remoteMaskFrameRepaintSentAt = 0;
        ApplyRemoteMaskCapture();
    }

    private void ApplyRemoteMaskCapture()
    {
        long deadline = _remoteMaskFrames.Deadline;
        bool conceal = _remoteMaskFrames.ConcealUnconfirmed;
#if NATIVE_A3_RETAINED_GPU
        if (_view.Content is NativeGpuTabViewport gpu)
        {
            gpu.SetRemoteMaskFrameCapture(deadline);
            return;
        }
#endif
        if (_view.Content is NativeRdpFrameViewport cpu)
        {
            bool capture = deadline > Environment.TickCount64;
            cpu.RemoteMaskFrame.SetCapture(capture);
            if (capture) cpu.RemoteMaskFrame.SetMarker(_remoteMaskFrameMarker);
        }
        NativeTabPresentation.SetRemoteMaskFrameCapture(_view, deadline, conceal);
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        _passwordLogin.Click -= OnPasswordLoginClick;
        _statusTick.Dispose();
        try
        {
            CancelWakeTakeover();
            ClearRemoteMaskFrame();
            DetachPresentationWindow();
#if NATIVE_A3_RETAINED_GPU
            (_view.Content as NativeGpuTabViewport)?.HideForDrain();
#endif
        }
        finally { await _lifecycle.RetireAsync(); }
    }
}
