using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private sealed record NativeTab(string Key,UserRow Row,Account Account,SoulLinkNativeTarget? Target,ManualDevRdpPanel Surface)
    {
        internal bool BackgroundStartup { get; init; }
        internal NativeAutomationLogin? Automation { get; init; }
        internal NativeTabLiveView? Live {get;set;}
        internal DevRdpRasterSize? Raster {get;set;}
        internal Task<NativeAuthorizationResult>? Preparation { get; set; }
        internal Task? ExplicitOpen { get; set; }
        internal bool ManualPreparing => Preparation is { IsCompleted: false };
        internal IDisposable? ModuleConnection { get; set; }
        internal Task? Retirement { get; set; }
    }
    private readonly Dictionary<string,NativeTab> _nativeTabs=new(StringComparer.Ordinal);
    private readonly HashSet<Task> _retiringNativeTabs = new();
    private IManualDevRdpProvider? _nativeTabProvider;
    private IVerifiedNativeTabPresentation? _verifiedNativePresentation;
    private static readonly NativeTabFence _verifiedNativeFence=new();

    private DevRdpRasterSize? ConfiguredRaster(Account a)=>DevRdpRasterSize.Explicit(a.RdpWidth,a.RdpHeight);
    private bool TryReadVerifiedTarget(Account account,SoulLinkNativeTarget? target,bool automatic,
        out SoulLinkNativeTarget? exact,out DevRdpRasterSize size)
    {
        exact=null;size=default;
        if((!App.IsMainUiQaFixture && _normalDevRdpEnrollment==null && !BoundDevA3.IsInstalledAcceptanceHost) ||
            _verifiedNativePresentation==null || target==null || ExactNativeTabTarget(target) is not {} allowed ||
            ConfiguredRaster(account) is not {} configured)return false;
        try
        {
            var approval=automatic && _normalDevRdpEnrollment is {} native?
                native.ReadStartupApproval(allowed.Target):automatic && App.IsNativeStartupQaFixture
                ?ReadSavedStartupApproval(allowed.Target):_verifiedNativePresentation.ReadApproval(allowed.Target);
            if(approval==null || !approval.ValidFor(allowed.Target) || approval.Requested!=configured ||
                automatic && !approval.PermitUnattended)return false;
            exact=allowed.Target;size=configured;return true;
        }
        catch(Exception){return false;}
    }

    internal NativeTabStatus? ReadVerifiedNativeTabStatus(string accountId) =>
        Dispatcher.CheckAccess() && _nativeTabs.TryGetValue(accountId,out var tab) && OwnsNativeTab(tab)
            ? tab.Live?.ReadStatus() : null;

    private bool HasNativeTab(UserRow? row)=>
        row!=null && _nativeTabs.TryGetValue(row.Account.Id,out var tab) && ReferenceEquals(tab.Row,row);

    private bool OwnsNativeTab(NativeTab tab)=>
        !RdpSessionOperation.IsDesktopExiting && !_closedForNativeStartup && tab.Retirement == null && !Dispatcher.HasShutdownStarted &&
        _nativeTabs.TryGetValue(tab.Key,out var selected) &&
        ReferenceEquals(selected,tab) && _rows.Contains(tab.Row) && ReferenceEquals(tab.Row.Account,tab.Account) &&
        tab.Account.RdpBackend==RdpClientBackend.SoulLink &&
        tab.Target==ManualDevTarget(tab.Account);

    private bool CloseNativeTab(UserRow row)
    {
        var tab=_nativeTabs.Values.FirstOrDefault(t=>ReferenceEquals(t.Row,row));
        if(tab==null)return false;
        ReleaseNativeTab(tab);
        return true;
    }

    private void ReleaseNativeTab(NativeTab tab) => _ = RetireNativeTabAsync(tab);

    private Task RetireNativeTabAsync(NativeTab tab)
    {
        if (!Dispatcher.CheckAccess())
            return Dispatcher.InvokeAsync(() => RetireNativeTabAsync(tab)).Task.Unwrap();
        if (tab.Retirement is { } retirement) return retirement;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.Retirement = completion.Task;
        // 已从界面移除的标签仍属于本页，直到工作进程及打开操作回收完毕。
        _retiringNativeTabs.Add(completion.Task);
        _ = CompleteNativeTabRetirementAsync(tab, completion);
        return completion.Task;
    }

    private async Task CompleteNativeTabRetirementAsync(NativeTab tab, TaskCompletionSource completion)
    {
        try
        {
            await DrainNativeTabAsync(tab);
            completion.SetResult();
        }
        catch (Exception ex)
        {
            ApplicationLog.Write("rdp-native-startup", $"stage=tab-retirement result=failed error={ex.GetType().Name}", tab.Account.UserName);
            completion.SetException(ex);
            _ = completion.Task.Exception;
        }
        finally { _retiringNativeTabs.Remove(completion.Task); }
    }

    private async Task DrainNativeTabAsync(NativeTab tab)
    {
        if (ReferenceEquals(_nativeTabs.GetValueOrDefault(tab.Key), tab)) _nativeTabs.Remove(tab.Key);
        try
        {
            if (tab.Live is { } live)
            {
                PublishRdpViewStatus(tab.Row);
                RdpViewStatus.DetachNative(tab.Key, live.ReadConnectionStatus);
            }
            _normalDevRdpEnrollment?.ClearManual(tab.Key);
            NativeRdpTabHost.Children.Remove(tab.Surface);
            if (tab.Row.Console is not { IsConnected: true } and not { IsRdpConnecting: true })
                _openedIds.Remove(tab.Key);
        }
        finally
        {
            try
            {
                await Task.WhenAll(tab.Surface.RetireAsync(), tab.Preparation ?? Task.CompletedTask,
                    tab.ExplicitOpen ?? Task.CompletedTask);
            }
            finally { tab.ModuleConnection?.Dispose(); }
        }
    }

    private Task CloseNativeTabsForQaExitAsync() => DrainAllNativeTabsAsync();

    private void CloseInvalidNativeTabs()
    {
        foreach(var tab in _nativeTabs.Values.ToArray())
        {
            if(OwnsNativeTab(tab))continue;
            ReleaseNativeTab(tab);
            if(ReferenceEquals(_viewing,tab.Row))
            {
                _viewing=null;
                ViewPage.Visibility=Visibility.Collapsed;
                ConfigPage.Visibility=Visibility.Visible;
                ViewOps.Visibility=Visibility.Collapsed;
            }
        }
    }

    internal void OnMainWindowClosed()
    {
        BeginNativeTabShutdown();
        _ = CloseRemoteViewportMaskAsync();
        CloseAllNativeTabs();
    }

    internal Task CloseNativeTabsForExitAsync()
    {
        BeginNativeTabShutdown();
        return Task.WhenAll(CloseRemoteViewportMaskAsync(), DrainAllNativeTabsAsync());
    }

    private void BeginNativeTabShutdown()
    {
        if (!_closedForNativeStartup)
        {
            _closedForNativeStartup = true;
            _nativeStartupWait?.Cancel();
        }
    }

    private Task DrainAllNativeTabsAsync()
    {
        Task[] retiring = _retiringNativeTabs.ToArray();
        // Capture pending tasks first, including any tab detached by a prior manual close.
        return Task.WhenAll(retiring.Concat(_nativeTabs.Values.ToArray().Select(RetireNativeTabAsync)));
    }

    private void CloseAllNativeTabs()
    {
        foreach(var tab in _nativeTabs.Values.ToArray())ReleaseNativeTab(tab);
    }

    private bool ShowSelectedNativeViewport()
    {
        foreach(var tab in _nativeTabs.Values)
        {
            BindNativeViewport(tab);

        }
        bool native=HasNativeTab(_viewing);
        NativeRdpTabHost.Visibility=_nativeTabs.Count>0?Visibility.Visible:Visibility.Collapsed;
        ApplyLayout();
        BtnFullScreen.IsEnabled=!native || CurrentNativePresentationView()?.ReadPresentation()!=null;
        RefreshNativePresentationToolbar();
        BtnReconnect.IsEnabled=!native || _viewing!=null &&
            _nativeTabs.TryGetValue(_viewing.Account.Id,out var liveTab) && liveTab.Live!=null;
        RefreshViewportAspect();
        return native;
    }

    private void ActivateNativeTab(UserRow row)
    {
        foreach(var other in _rows)other.Console?.SetForegroundActive(false);
        _focusTile=null;
        _viewing=row;
        _showGeneralSettings=false;
        _openedIds.Add(row.Account.Id);
        SetBusyVisible(false);
        ConfigPage.Visibility=Visibility.Collapsed;
        ViewPage.Visibility=Visibility.Visible;
        ViewOps.Visibility=Visibility.Visible;
        SetShieldReleased(false);
        SyncNativeVisibility();
        RenderTabs();
    }

    internal Task<(bool ok, string msg)> RequestScheduledSessionLoginAsync(string accountId, Func<bool> authorize, CancellationToken ct) =>
        Dispatcher.InvokeAsync(async () =>
        {
            if (_rows.Count == 0) RebuildUserList();
            var row = _rows.SingleOrDefault(item => item.Account.Id == accountId);
            if (row == null || !AccountScope.UsesLocalDelivery(row.Account) || AccountScope.IsPrimaryUser(row.Account))
                return (false, "找不到可自动登录的本机 Windows 账号。");
            var account = row.Account;
            var target = ModuleMessaging.RdpTarget.From(account);
            var backend = account.RdpBackend;
            bool Allowed() => !ct.IsCancellationRequested && authorize() && _rows.Contains(row) &&
                App.Config.Accounts.Contains(account) && account.RdpBackend == backend &&
                ModuleMessaging.RdpTarget.From(account) == target && AccountScope.IsAllowed(account);
            if (!Allowed()) return (false, "排程或账号配置已更改。");
            var local = RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId);
            if (local.error != null) return (false, local.error);
            if (local.session != null) return (true, "Windows 会话已登录。");
            if (RdpBackendPolicy.UsesLegacy(account))
            {
                if (Allowed()) LogRdpIntent(account, "schedule", "submitted");
                return await RunSessionOpAsync(account.UserName, FlowRunner.SessionOpKind.Login, 0, accountId, Allowed);
            }
            if (ManualAgentMode.Enabled) return (false, "当前为手动代理模式。");
            await OpenNativeTabAsync(row, automatic: true, scheduledLogin: Allowed);
            if (!_nativeTabs.TryGetValue(accountId, out var tab) || !OwnsNativeTab(tab) || tab.Live is not { } view)
                return (false, "SoulLink RDP 缺少可用于自动登录的已核验连接配置。");
            while (Allowed() && OwnsNativeTab(tab))
            {
                if (view.ReadPictureStatus().Ready) return (true, "SoulLink RDP 已确认登录。");
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
            return (false, "排程或目标连接已更改。");
        }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.Unwrap();

    private async Task<string?> OpenNativeTabAsync(UserRow row,bool automatic=false,bool startupPrepared=false,
        Func<bool>? scheduledLogin=null, Func<bool>? commandLogin=null,
        NativeAutomationLogin? automation=null, RdpSessionOperation.Session? expectedLogin=null)
    {
        if (RdpSessionOperation.IsDesktopExiting || _closedForNativeStartup || Dispatcher.HasShutdownStarted)
            return "应用正在退出。";
        if (AccountScope.IsPrimaryUser(row.Account)) return "主会话无需连接 RDP。";
        bool CommandAllowed() => commandLogin?.Invoke() != false;
        bool AutoAllowed()=>!ManualAgentMode.Enabled && (commandLogin != null ? CommandAllowed() :
            scheduledLogin != null ? scheduledLogin() :
            !CommandBlocksAutoRdp(row.Account.Id) && OpensAutomatically(row.Account.Id));
        if (automatic && !AutoAllowed()) return null;
        CloseInvalidNativeTabs();
        if (!automatic && _normalDevRdpEnrollment == null) RefreshSoulLinkRdpModule();
        if (!_isMainQaView && !App.IsNativeStartupQaFixture && _normalDevRdpEnrollment == null)
        {
            if (automatic) PublishManualRequiredForAuto(row);
            else _manualDevRdp.ShowUnavailable(NativeRdpUnavailableReason());
            return NativeRdpUnavailableReason();
        }
        var module = _nativeRdpModule;
        var account=row.Account;
        bool LegacyOccupied()=>row.Console is { IsConnected:true } or { IsRdpConnecting:true };
        if(LegacyOccupied())
        {
            if(automatic){PublishManualRequiredForAuto(row);return null;}
            _manualDevRdp.ShowUnavailable(ManualDevBlockedMessage);
            LogBus.Warn("未抢占原画面",ManualDevBlockedMessage);
            return ManualDevBlockedMessage;
        }
        if(_nativeTabs.TryGetValue(account.Id,out var opened))
        {
            bool busy = _normalDevRdpEnrollment==null || opened.ManualPreparing || opened.Live?.IsOpeningOrConnected==true;
            // An explicit flow request can retry a failed tab, but must not focus or replace a live one.
            if (automation != null && busy) return null;
            if(automation == null && NativePictureOpenGuard.Reuse(automatic, busy,
                ()=>{
                    ActivateNativeTab(row);
                    if(_normalDevRdpEnrollment==null)opened.Live?.RequestManualOpen();
                }))return null;
            ReleaseNativeTab(opened);
        }

        var target=ManualDevTarget(account);
        if(automatic && !startupPrepared && _normalDevRdpEnrollment is {} trust && target!=null && ExactNativeTabTarget(target) is {} scope)
        {
            await trust.RestoreAsync(scope.Target);
            if(RdpSessionOperation.IsDesktopExiting || _closedForNativeStartup || Dispatcher.HasShutdownStarted ||
                !AutoAllowed() || !_rows.Contains(row) || !ReferenceEquals(row.Account,account) || LegacyOccupied() ||
                ManualDevTarget(account)!=target)return null;
            if(_nativeTabs.TryGetValue(account.Id,out var raced))
            {
                // Manual Open may already own the account while startup awaits the saved record.
                if(OwnsNativeTab(raced))NativePictureOpenGuard.Reuse(automatic,true,()=>ActivateNativeTab(row));
                return null;
            }
        }
        bool verified=TryReadVerifiedTarget(account,target,automatic,out var managed,out var size);
        if (expectedLogin != null && !verified)
            return "无法在后台恢复原桌面。请从账号页手动打开画面。";
        bool scopedLogin=(scheduledLogin!=null || commandLogin!=null) && !verified && target is { LocalDelivery:true };
        if(automatic && ((!verified && !scopedLogin) || !AutoAllowed()))
        {
            if(scheduledLogin==null)PublishManualRequiredForAuto(row);
            return null;
        }
        var surface=new ManualDevRdpPanel(_nativeTabProvider,null,true);
        surface.Bind(target,true);
        surface.SelectManual(true);
        var tab=new NativeTab(account.Id,row,account,target,surface)
        {
            BackgroundStartup = startupPrepared || automation != null,
            Automation = automation
        };
        if (module != null && (!ReferenceEquals(module, SoulLinkRdpModule.Active) ||
            (tab.ModuleConnection = module.RegisterConnection(() => RetireNativeTabAsync(tab))) == null))
            return "SoulLink RDP 原生组件不可用，请重新打开远程控制。";
        _nativeTabs.Add(account.Id,tab);
        NativeRdpTabHost.Children.Add(surface);
        NativeManualPointerGesture.BindTileSelection(surface,
            () => CurrentLayoutMode != ConsoleLayoutMode.Single && !ReferenceEquals(_viewing, row) && OwnsNativeTab(tab) &&
                tab.Live?.IsPointerOverConnectionCommands != true,
            () => ActivateNativeTab(row));
        if(!automatic)ActivateNativeTab(row);
        else _openedIds.Add(account.Id);
        if(target is not {} exact || !ManualDevRdpPanel.Eligible(exact))
        {
            const string message = "当前账号连接设置无效。请检查地址、端口和 Windows 登录名。";
            tab.ModuleConnection?.Dispose();
            surface.ShowUnavailable(message);
            return message;
        }

        bool StillOwns()=>OwnsNativeTab(tab) && !LegacyOccupied() && CommandAllowed();
        NativeAuthorizationResult reason=NativeAuthorizationResult.Unavailable;
        if((!automatic || scopedLogin) && _normalDevRdpEnrollment is {} authority && ExactNativeTabTarget(exact) is {} permitted)
        {
            surface.ShowUnavailable("正在核实该账号的本机 Windows RDP 监听器。");
            bool Preparing()=>StillOwns() && (!scopedLogin || AutoAllowed());
            tab.Preparation = authority.PrepareManualAsync(permitted.Target, () => Ui(Preparing));
            reason = await tab.Preparation;
            if(!Preparing())return "此用户的连接配置或授权已更改。";
            verified=reason==NativeAuthorizationResult.Ready && TryReadVerifiedTarget(account,target,false,out managed,out size);
        }
        if(verified && managed!=null)
        {
            if (!startupPrepared && (!automatic || AutoAllowed()))
                LogRdpIntent(account, automation != null ? "automation" : commandLogin != null ? "command" : scheduledLogin != null ? "schedule" :
                    automatic ? "startup" : "manual", "submitted");
            bool RasterCurrent()=>StillOwns() && ConfiguredRaster(account)==size &&
                (!scopedLogin || AutoAllowed());
            surface.ShowAcceptance(exact,current=>tab.Live=new NativeTabLiveView(
                _verifiedNativePresentation!,_verifiedNativeFence,managed,current,
                ()=>Dispatcher.CheckAccess()?AutoAllowed():Dispatcher.Invoke(AutoAllowed,
                    System.Windows.Threading.DispatcherPriority.Send,System.Threading.CancellationToken.None,TimeSpan.FromSeconds(2)),
                !automatic ? NativeTabIntent.Manual : scopedLogin ? NativeTabIntent.ScopedLogin : NativeTabIntent.Auto,

                _normalDevRdpEnrollment is not {} native?null:
                    ()=>native.PrepareManualAsync(managed,()=>Ui(RasterCurrent)),
                () =>
                {
                    RefreshNativePresentationToolbar();
                    RefreshNativeScaleControls(HasNativeTab(_viewing));
                    OnRemoteMaskPresentationChanged(tab.Row);
                    if (ReferenceEquals(tab.Row, _viewing)) RefreshInputIndicator();
                },()=>
                {
                    OnNativePictureOrLogoffChanged(tab.Row);
                    RefreshNativeGraphicsCurrent(account);
                },
                ()=>_isFullScreen && App.Config.Settings.RdpKeepPictureInFullScreen,
                ()=>account.RdpInputIdleSeconds,()=>!account.RdpHideConnectionInfo,()=>account.RdpBgiIdleSeconds,
                frontendOnly=>ReadAutomaticMaskStyle(account,frontendOnly),()=>account.RdpInitialRenderMode,
                ()=>row.Console?.InputMode==SoulLink.Controls.ConsoleInputMode.FreeLook,
                sessionId=>RelayClient.FindLiveForAccount(account, sessionId, out _),
                FixtureStartupAuthority == null ? null : static (_, _, _) => new(null, NoLogin: true), expectedLogin),RasterCurrent);
            if (tab.Live is {} live)
            {
                live.IsSelectedPicture = () => IsVisible && ViewPage.IsVisible && !_changingFullScreenLayout &&
                    ReferenceEquals(CurrentNativePresentationView(),live);
                live.IsFullScreen = () => _isFullScreen;
                live.ToggleScreen = ToggleFullScreen;
                RdpViewStatus.AttachNative(tab.Key, live.ReadConnectionStatus);
                live.TilePresentationModeButton.Tag = tab;
                live.TilePresentationModeButton.Click += BtnNativeViewMode_Click;
                BindTileScaleButton(live.TileScaleButton, row);
                BindRemoteMaskButton(live.TileMaskButton, row);
                BindConnectionTakeover(tab, live);
            }
            if(automatic)RenderTabs();
            SyncNativeVisibility();
            return tab.Live == null ? "未能打开此账号的 SoulLink RDP 验证。" : null;
        }
        if(_normalDevRdpEnrollment!=null && ExactNativeTabTarget(exact)!=null)
        {
            string message=reason switch
            {
                NativeAuthorizationResult.ListenerUnavailable=>exact.LocalDelivery
                    ? "无法核验本机 Windows RDP 监听器及其证书。请检查 Windows 远程桌面设置。"
                    : "无法读取远程 RDP 证书指纹。请在用户配置中填写该主机证书的 SHA-256 指纹。",
                NativeAuthorizationResult.BindingUnavailable=>"无法读取或保存此账号的本机连接记录。请检查 SoulLink 配置目录。",
                _=>"无法使用此账号的连接配置。请检查登录名、已保存密码和画面尺寸。"
            };
            LogBus.Warn("SoulLink RDP 未连接",message);
            surface.ShowUnavailable(message);
            tab.ModuleConnection?.Dispose();
            return message;
        }
        var explicitOpen = surface.OpenExplicitAsync(exact,StillOwns,LegacyOccupied);
        tab.ExplicitOpen = explicitOpen;
        try { return await explicitOpen; }
        finally { tab.ModuleConnection?.Dispose(); }
    }
}
