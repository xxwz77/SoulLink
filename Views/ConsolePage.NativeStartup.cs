using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

internal interface INativeStartupQaAuthority
{
    bool Available { get; }
    Task RestoreExisting(SoulLinkNativeTarget target);
    NativeTabApproval? ReadExisting(SoulLinkNativeTarget target);
    Task Delay(TimeSpan interval);
}

public partial class ConsolePage
{
    private readonly Dictionary<string,NativeStartupDecision> _nativeStartupDecisions=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Task> _runningStartupRestore=new(StringComparer.Ordinal);
    private bool _nativeStartupQueued;
    private bool _startupIntentLogged;
    private CancellationTokenSource? _nativeStartupWait;

    private void NotifyNativeStartupViewportChanged()
    {
        if (_nativeStartupWait != null) _nativeStartup.ViewportChanged();
    }

    private static bool HasStartupGpuPreference(Account account,SoulLinkNativeTarget target)
    {
#if NATIVE_A3_RETAINED_GPU
        return A3TabGraphicsDiagnostic.HasSavedGpuPreference(target,account.RdpNativeGraphicsAdapter);
#else
        return false;
#endif
    }

    private INativeStartupQaAuthority? FixtureStartupAuthority =>
        App.IsNativeStartupQaFixture && _verifiedNativePresentation is INativeStartupQaAuthority { Available: true } fixture
            ? fixture : null;
    private Task RestoreExistingStartupApprovalAsync(SoulLinkNativeTarget target)=>
        _normalDevRdpEnrollment?.RestoreAsync(target)??FixtureStartupAuthority?.RestoreExisting(target)??Task.CompletedTask;
    private NativeTabApproval? ReadSavedStartupApproval(SoulLinkNativeTarget target)=>
        _normalDevRdpEnrollment?.ReadStartupApproval(target)??FixtureStartupAuthority?.ReadExisting(target);

    internal void QueueNativeStartupFromMainWindow()
    {
#if NATIVE_A3_TAB_GFX_DIAGNOSTIC
        if(A3TabGraphicsDiagnostic.IsRenderedCpuTest)return;
#endif
        if(_nativeStartupQueued || _closedForNativeStartup || Dispatcher.HasShutdownStarted)return;
        _nativeStartupQueued=true;
        var window=MainWindowRef;
        bool interacted=false;
        MouseButtonEventHandler mouse=(_,_)=>interacted=true;
        MouseWheelEventHandler wheel=(_,_)=>interacted=true;
        KeyEventHandler key=(_,_)=>interacted=true;
        if(window!=null)
        {
            window.AddHandler(Mouse.PreviewMouseDownEvent,mouse,true);
            window.AddHandler(Mouse.PreviewMouseWheelEvent,wheel,true);
            window.AddHandler(Keyboard.PreviewKeyDownEvent,key,true);
        }
        _=Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(async ()=>
        {
            try{await RunNativeStartupFromWindowAsync(() => !interacted);}
            finally
            {
                if(window!=null)
                {
                    window.RemoveHandler(Mouse.PreviewMouseDownEvent,mouse);
                    window.RemoveHandler(Mouse.PreviewMouseWheelEvent,wheel);
                    window.RemoveHandler(Keyboard.PreviewKeyDownEvent,key);
                }
            }
        }));
    }

    internal void ResumeNativeStartupWithAvailablePresentation()
    {
        if (_nativeStartupQueued) _ = RunNativeStartupFromWindowAsync();
    }

    private async Task RunNativeStartupFromWindowAsync(Func<bool>? maySelectGpu = null)
    {
        if (_nativeStartupWait != null || _closedForNativeStartup || Dispatcher.HasShutdownStarted) return;
        using var wait = new CancellationTokenSource();
        _nativeStartupWait = wait;
        var owner = Window.GetWindow(this) ?? MainWindowRef;
        if (owner != null)
        {
            owner.StateChanged += WindowChanged;
            owner.IsVisibleChanged += ViewChanged;
        }
        IsVisibleChanged += ViewChanged;
        SizeChanged += ViewportSizeChanged;
        ViewPage.IsVisibleChanged += ViewChanged;
        ConfigPage.IsKeyboardFocusWithinChanged += ViewChanged;
        ViewportScroll.SizeChanged += ViewportSizeChanged;
        try
        {
            RefreshRdpAccountProjection();
            if(!Current())
            {
                if(_rows.Any(r=>r.Account.RdpBackend==RdpClientBackend.SoulLink && OpensAutomatically(r.Account.Id)))
                    LogNativeStartup("window-blocked");
                return;
            }
            if(FixtureStartupAuthority is {} fixture)
                await _nativeStartup.RunAsync(Current,Read,PrepareAndSubmit,Record,fixture.Delay,wait.Token);
            else
                await _nativeStartup.RunAsync(Current,Read,PrepareAndSubmit,Record,cancellationToken:wait.Token);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
        catch(Exception) {LogNativeStartup("startup-preparation-failed");}
        finally
        {
            if (owner != null)
            {
                owner.StateChanged -= WindowChanged;
                owner.IsVisibleChanged -= ViewChanged;
            }
            IsVisibleChanged -= ViewChanged;
            SizeChanged -= ViewportSizeChanged;
            ViewPage.IsVisibleChanged -= ViewChanged;
            ConfigPage.IsKeyboardFocusWithinChanged -= ViewChanged;
            ViewportScroll.SizeChanged -= ViewportSizeChanged;
            _nativeStartupWait = null;
            _runningStartupRestore.Clear();
        }

        void WindowChanged(object? sender, EventArgs args) => NotifyNativeStartupViewportChanged();
        void ViewChanged(object sender, DependencyPropertyChangedEventArgs args) => NotifyNativeStartupViewportChanged();
        void ViewportSizeChanged(object sender, SizeChangedEventArgs args) => NotifyNativeStartupViewportChanged();

        bool Current()=>(_normalDevRdpEnrollment!=null || FixtureStartupAuthority!=null) &&
            !_closedForNativeStartup && !Dispatcher.HasShutdownStarted && !ManualAgentMode.Enabled;
        IReadOnlyList<NativeStartupSlot> Read()
        {
            bool recordIntent = !_startupIntentLogged;
            _startupIntentLogged = true;
            return _rows.Select(row =>
            {
                var account = row.Account;
                var target = ManualDevTarget(account) is { } raw ? ExactNativeTabTarget(raw)?.Target : null;
                if (recordIntent) LogRdpIntent(account, "startup", "configured");
                return new NativeStartupSlot(account.Id, account.RdpBackend == RdpClientBackend.SoulLink && target != null,
                    target is { LocalDelivery: true } or { CertificateFingerprint: not null }, OpensAutomatically(account.Id),
                    row.Console is { IsConnected: true } or { IsRdpConnecting: true });
            }).ToArray();
        }
        async Task<NativeStartupDecision> PrepareAndSubmit(string id)
        {
            var currentRows=_rows.Where(r=>string.Equals(r.Account.Id,id,StringComparison.Ordinal)).Take(2).ToArray();
            if(currentRows.Length!=1)return NativeStartupDecision.ScopeChanged;
            var row=currentRows[0];var account=row.Account;
            if(HasNativeTab(row))return NativeStartupDecision.ExistingPreview;
            if(!Current() || CommandBlocksAutoRdp(id) || !OpensAutomatically(id) || ManualDevTarget(account) is not {} target ||
                ExactNativeTabTarget(target) is not {} exact)return NativeStartupDecision.ScopeChanged;
            if (!TryReadVerifiedTarget(account,target,true,out _,out _))
            {
                if(!_runningStartupRestore.TryGetValue(id,out var restore) || restore.IsCompleted)
                    _runningStartupRestore[id]=restore=RestoreExistingStartupApprovalAsync(exact.Target);
                try{await restore.WaitAsync(TimeSpan.FromSeconds(2),wait.Token);}
                catch(TimeoutException){return NativeStartupDecision.WaitingForSavedApproval;}
            }
            if(!Current() || CommandBlocksAutoRdp(id) || !OpensAutomatically(id) || !_rows.Contains(row) || !ReferenceEquals(row.Account,account) ||
                !App.Config.Accounts.Any(a=>ReferenceEquals(a,account)) ||
                account.RdpBackend!=RdpClientBackend.SoulLink || ManualDevTarget(account)!=target)
                return NativeStartupDecision.ScopeChanged;
            if(HasNativeTab(row))return NativeStartupDecision.ExistingPreview;
            if(row.Console is {IsConnected:true} or {IsRdpConnecting:true})return NativeStartupDecision.ExistingLegacy;
            if(!TryReadVerifiedTarget(account,target,true,out _,out _))
                return _normalDevRdpEnrollment?.NeedsExplicitStartupOptIn(exact.Target)==true
                    ?NativeStartupDecision.NeedsExplicitOptIn:NativeStartupDecision.WaitingForSavedApproval;
            bool reveal=false;
            if(HasStartupGpuPreference(account,exact.Target))
            {
                if (owner is not { IsVisible: true, WindowState: not WindowState.Minimized } || _isFullScreen)
                    return NativeStartupDecision.PicturePageBusy;
                if (!IsVisible && (owner is not MainWindow main || !main.TryShowStartupRdpPage(this)))
                    return NativeStartupDecision.PicturePageBusy;
                if (!IsVisible || ActualWidth < 1 || ActualHeight < 1)
                    return NativeStartupDecision.PicturePageBusy;

                if (!ViewPage.IsVisible || CurrentLayoutMode == ConsoleLayoutMode.Single && !ReferenceEquals(_viewing, row))
                {
                    // An automatically selected configuration row is not an active edit.
                    // The GPU can select its tab once the console is ready, while CPU tabs keep their sessions.
                    bool anotherGpu = _viewing != null && !ReferenceEquals(_viewing, row) &&
                        ManualDevTarget(_viewing.Account) is { } other && HasStartupGpuPreference(_viewing.Account, other);
                    if (ConfigPage.IsKeyboardFocusWithin || anotherGpu ||
                        _viewing != null && !ReferenceEquals(_viewing, row) && maySelectGpu?.Invoke() != true)
                        return NativeStartupDecision.PicturePageBusy;
                    reveal=true;
                }
            }
            await OpenNativeTabAsync(row,automatic:true,startupPrepared:true,revealStartup:reveal);
            return _nativeTabs.TryGetValue(id,out var opened) && OwnsNativeTab(opened) && opened.Live!=null
                ?NativeStartupDecision.Submitted:NativeStartupDecision.CouldNotPrepare;
        }
        void Record(string id,NativeStartupDecision decision)
        {
            if(_nativeStartupDecisions.TryGetValue(id,out var old) && old==decision)return;
            _nativeStartupDecisions[id]=decision;
            RefreshAccountAutoConnectCheck();
            var row=_rows.FirstOrDefault(row=>row.Account.Id==id);
            if (row != null) LogRdpIntent(row.Account, "startup", decision.ToString());
            else LogNativeStartup($"source=startup account={RdpAccountTag(id)} state={decision}");
        }
    }

    private string? ExplainNativeStartupDecision(Account account,bool saved)
    {
        if(!_nativeStartupDecisions.TryGetValue(account.Id,out var decision))return null;
        var live=_nativeTabs.TryGetValue(account.Id,out var tab) && OwnsNativeTab(tab)?tab.Live:null;
        if(live?.ReadPictureStatus().Ready==true)return "SoulLink RDP 画面已连接。计划任务代理状态单独显示。";
        if(decision==NativeStartupDecision.Submitted && live?.ReadStatus() is {} state)
            return state.State switch
            {
                NativeTabState.RetryWaiting or NativeTabState.CheckingPeer or NativeTabState.Authenticating
                    when state.PictureRecovery != NativePictureRecoveryReason.None => "正在自动恢复画面，等待新连接的首帧。",
                NativeTabState.RetryWaiting=>"画面连接已中断，正在有限次重连。",
                NativeTabState.NeedsTargetApproval or NativeTabState.ProviderUnavailable=>"自动连接已停止，启动授权或原生后端无法核实。",
                NativeTabState.AccountBusy=>"已有此账号的连接仍在关闭，未另开连接。",
                NativeTabState.PeerRejected or NativeTabState.TargetChanged=>"自动连接已停止，未能核实受信对端。",
                _ when NativeRdpInitialNegotiation.ReadMessage(state.State) is { } negotiation => negotiation,
                NativeTabState.AuthenticationRejected or NativeTabState.SavedCredentialUnavailable=>"自动连接已停止，保存的凭据未通过或不可用。",
                NativeTabState.GraphicsCandidateUnavailable=>"自动连接未能使用已选的 GPU。请检查图形设备设置。",
                _ when state.ReconnectRefusal is { } refusal=>refusal,
                NativeTabState.PictureRecoveryStopped=>"未能确认新画面，自动恢复已停止。",
                NativeTabState.SizeMismatch=>"自动连接已停止，画面尺寸与此账号设置不符。",
                NativeTabState.Cancelled or NativeTabState.Stopped or NativeTabState.Failed=>"本次启动未建立或已结束画面连接。",
                _=>"本次启动已提交画面连接，尚未确认画面已连接。"
            };
        return decision switch
        {
            NativeStartupDecision.WaitingForSavedApproval=>"启动时正在核实此账号已有的授权，尚未连接。",
            NativeStartupDecision.NeedsExplicitOptIn=>"本账号未启用后台自动连接。请到设置的「启动后自动连接」重新勾选。",
            NativeStartupDecision.NoReadySavedApproval when saved=>"此账号已有授权，但本次启动等待时未能核实，未自动连接。",
            NativeStartupDecision.NoReadySavedApproval=>"本次启动未能核实已有授权，未自动连接。",
            NativeStartupDecision.ExistingLegacy=>"未接管此账号已有的其他 RDP 画面。",
            NativeStartupDecision.PicturePageBusy=>"等待 GPU 画面窗口就绪，之后会自动连接。",
            NativeStartupDecision.ScopeChanged or NativeStartupDecision.Cancelled=>"本次启动未发出连接：账号或授权条件已变更。",
            NativeStartupDecision.CouldNotPrepare=>"本次启动无法准备原生画面，未切换其他客户端。",
            _=>null
        };
    }

    internal NativeStartupDecision? NativeStartupForQa(string id) =>
        App.IsNativeStartupQaFixture && _nativeStartupDecisions.TryGetValue(id,out var found)?found:null;
    internal bool NativeStartupHasSwitchedPageForQa()=>
        !App.IsNativeStartupQaFixture || _viewing!=null || ViewPage.IsVisible;

    private static void LogNativeStartup(string phase)
    {
        if(!App.IsNativeStartupQaFixture)ApplicationLog.Write("rdp-native-startup",phase);
    }

    private static readonly byte[] RdpLogKey = RandomNumberGenerator.GetBytes(32);
    private static string RdpAccountTag(string id) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(RdpLogKey, Encoding.UTF8.GetBytes(id)))[..12];

    internal static void LogRdpIntent(Account account, string source, string state)
    {
        if (App.IsNativeStartupQaFixture || App.IsMainUiQaFixture || string.IsNullOrWhiteSpace(account.Id)) return;
        LogNativeStartup($"source={source} account={RdpAccountTag(account.Id)} backend={account.RdpBackend} " +
            $"startup_selected={OpensAutomatically(account.Id)} state={state}");
    }
}
