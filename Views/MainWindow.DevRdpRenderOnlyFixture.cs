using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private async Task VerifyQaRenderOnlyForFixtureAsync()
    {
        if(!App.IsMainUiQaFixture || _qaConsole==null)throw new InvalidOperationException();
        using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeLimit.Token;
        var provider = new RenderOnlyFixtureProvider();
        var console = new ConsolePage(null,true,provider);
        var old = _qaConsole;
        var root = (DockPanel)Content;
        root.Children.Remove(old);
        root.Children.Add(console);
        _qaConsole = console;
        var a2 = App.Config.Accounts.Single(a => a.Id=="fixture-a2");
        var a3 = App.Config.Accounts.Single(a => a.Id=="fixture-a3");

        console.SelectQaAccount(a2);
        console.ClickQaOpenForFixture();
        await UntilAsync(() => provider.Attempts.ContainsKey("A2"),ct);
        var first = provider.Attempts["A2"];
        await UntilAsync(() => console.ReadVerifiedNativeTabStatus(a2.Id)?.State == NativeTabState.CheckingPeer,ct);
        await UntilAsync(() => console.RenderOnlyStatusForFixture().Contains("核验",StringComparison.Ordinal),ct);
        console.VerifyRenderOnlyChromeForFixture(false,"核验");
        console.AssertNativeHeaderForFixture(a2.Id,false);
        Console.WriteLine("render-only: peer pending confirmed");
        first.Accept(true);
        await UntilAsync(() => console.ReadVerifiedNativeTabStatus(a2.Id)?.State == NativeTabState.Connected &&
            first.Viewport?.IsVisible == true,ct);
        console.VerifyRenderOnlyChromeForFixture(true);
        console.SetRenderOnlyConnectionInfoForFixture(show: false);
        console.VerifyRenderOnlyChromeForFixture(true, showConnectionInfo: false);
        var firstSurface = first.Viewport;
        console.AssertExistingManualIndicatorForFixture(NativeManualCondition.Locked);
        console.ClickExistingManualIndicatorForFixture();
        if(first.Manual.Clicks!=1)throw new InvalidOperationException("Top indicator did not select exact A2 view.");
        console.AssertExistingManualIndicatorForFixture(NativeManualCondition.Unlocking);
        console.AssertUnavailableNativeLogoffForFixture();
        if(first.Disposals!=0 || provider.BindCount!=1)
            throw new InvalidOperationException("Unavailable native logoff closed or rebound an active picture.");
        Console.WriteLine("PASS original native Logoff restored and honest disabled; toolbar/menu cannot fall through to legacy WTS.");
        first.Manual.Accept();
        console.AssertNativeHeaderForFixture(a2.Id,true);
        console.AssertExistingManualIndicatorForFixture(NativeManualCondition.Taken);
        console.VerifyNativeModeToolbarForFixture(DevGraphicsMode.Normal);
        console.ClickNativeModeForFixture(DevGraphicsMode.Reduced);
        console.VerifyNativeModeToolbarForFixture(DevGraphicsMode.Reduced);
        console.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        console.VerifyNativeModeToolbarForFixture(DevGraphicsMode.Hidden);
        if(firstSurface?.Opacity!=1 ||
            NativeFixtureImage(firstSurface)?.Source is not BitmapSource)
            throw new InvalidOperationException("Frozen mode no longer shows its last successful local output.");
        console.AssertExistingManualIndicatorForFixture(NativeManualCondition.Unavailable);
        console.ClickExistingManualIndicatorForFixture();
        if(first.Manual.Clicks!=1)throw new InvalidOperationException("Hidden view accepted local input.");
        console.AssertNativeHeaderForFixture(a2.Id,true,expectsNoInput:true);
        console.ClickNativeModeForFixture(DevGraphicsMode.Normal);
        console.VerifyNativeModeToolbarForFixture(DevGraphicsMode.Normal);
        if(firstSurface?.Opacity!=1 || provider.BindCount!=1)
            throw new InvalidOperationException("Restore did not reuse the same verified view.");
        console.AssertExistingManualIndicatorForFixture(NativeManualCondition.Locked);
        console.SetRenderOnlyConnectionInfoForFixture(show: true);
        Console.WriteLine("render-only: first ready fills view confirmed; exact toolbar activation and Hidden relock verified");

        // Actual hide/show keeps the one existing view; no diagnostics row comes back.
        Hide(); Show();
        await UntilAsync(() => first.Viewport?.IsVisible == true,ct);
        console.VerifyRenderOnlyChromeForFixture(true);
        if(!ReferenceEquals(firstSurface,first.Viewport) || first.Disposals!=0 || provider.BindCount!=1)
            throw new InvalidOperationException("Temporary visibility recreated the verified view.");

        console.SelectQaAccount(a3);
        console.ClickQaOpenForFixture();
        await UntilAsync(() => provider.Attempts.ContainsKey("A3"),ct);
        var second = provider.Attempts["A3"];
        Console.WriteLine("render-only: A3 provider attached");
        second.Accept(false);
        await UntilAsync(() => console.ReadVerifiedNativeTabStatus(a3.Id)?.State == NativeTabState.PeerRejected,ct);
        await UntilAsync(() => console.RenderOnlyStatusForFixture().Contains("核验失败",StringComparison.Ordinal),ct);
        console.VerifyRenderOnlyChromeForFixture(false,"核验失败");
        if(console.NativeModeToolbarVisibleForFixture())throw new InvalidOperationException("Unsupported state exposed fake modes.");
        console.AssertExistingManualIndicatorForFixture(NativeManualCondition.Unavailable);
        console.ClickExistingManualIndicatorForFixture();
        if(first.Manual.Clicks!=1 || second.Manual.Clicks!=0)throw new InvalidOperationException("Wrong/failed selection forwarded takeover.");
        console.AssertNativeHeaderForFixture(a3.Id,false);
        console.AssertNativeHeaderForFixture(a2.Id,true);
        provider.RetryA3 = true;
        Console.WriteLine("render-only: A3 rejected state confirmed");
        console.ShowQaConfigForFixture();
        console.ClickQaOpenForFixture();
        await UntilAsync(() => console.ReadVerifiedNativeTabStatus(a3.Id)?.State == NativeTabState.Connected &&
            second.Viewport?.IsVisible == true,ct);
        console.VerifyRenderOnlyChromeForFixture(true);

        a2.RdpColorDepth=16; // persisted legacy preference is not the native wire format
        console.SelectQaAccount(a2);
        console.UpdateLayout();
        console.VerifyNativeConnectionSettingsForFixture();
        console.VerifyNativeVideoSettingsForFixture();
        if(a2.RdpColorDepth!=16)throw new InvalidOperationException("Native options overwrote saved legacy color depth.");
        Console.WriteLine("render-only: checking settings");
        if(first.Disposals!=0 || second.Disposals!=0 || provider.BindCount!=2)
            throw new InvalidOperationException("Settings navigation changed permissions or connection.");
        console.FocusQaNativeTabForFixture("A2");
        console.CloseQaNativeTabForFixture();
        await UntilAsync(() => first.Disposals==1,ct);
        if(second.Disposals!=0 || provider.BindCount!=2)
            throw new InvalidOperationException("Disconnect was not scoped to A2.");
        console.SelectQaAccount(a3);
        console.UpdateLayout();
        console.VerifyNativeConnectionSettingsForFixture();
        console.FocusQaNativeTabForFixture("A3");
        console.VerifyRenderOnlyChromeForFixture(true);
        console.AssertNativeHeaderForFixture(a3.Id,true);
        second.EndBeforeDisposal();
        await UntilAsync(()=>console.IsNativeHeaderGreenForFixture(a3.Id)==false,ct);
        console.AssertNativeHeaderForFixture(a3.Id,false);
        if(second.Disposals!=0)throw new InvalidOperationException("Disconnect fixture released storage before checking stale green.");
        second.FinishDisposal();
        console.CloseQaNativeTabForFixture();
        Console.WriteLine("PASS native account picture dot verifies own first frame, stays green for Hidden, clears immediately on ended same stream while disposing.");
        Console.WriteLine("render-only: checking normal disconnect");
        await UntilAsync(() => second.Disposals==1,ct);
        await console.CloseQaViewAsync();
        Console.WriteLine("PASS verified real ConsolePage tabs: render-only fills entire host; compact pending/failure; hide/show reuses viewport; direct open and scoped toolbar disconnect.");
    }

    private async Task VerifyQaNativeScopedLogoffForFixtureAsync()
    {
        if(!App.IsMainUiQaFixture || _qaConsole==null)throw new InvalidOperationException();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct=timeout.Token;
        var port=new RenderOnlyFixtureProvider();
        var c=new ConsolePage(null,true,port);
        var root=(DockPanel)Content;
        root.Children.Remove(_qaConsole);root.Children.Add(c);_qaConsole=c;
        var a2=App.Config.Accounts.Single(a=>a.Id=="fixture-a2");
        var a3=App.Config.Accounts.Single(a=>a.Id=="fixture-a3");
        string originalLogin = a3.RdpUserName;
        a3.RdpUserName = @".\A3";
        c.SelectQaAccount(a2);c.ClickQaOpenForFixture();
        await UntilAsync(()=>port.Attempts.ContainsKey("A2"),ct);
        var keep=port.Attempts["A2"];keep.Accept(true);
        await UntilAsync(()=>c.ReadVerifiedNativeTabStatus(a2.Id)?.State==NativeTabState.Connected &&
            keep.Viewport?.IsVisible==true,ct);
        c.SelectQaAccount(a3);c.ClickQaOpenForFixture();
        await UntilAsync(()=>port.Attempts.ContainsKey("A3"),ct);
        var selected=port.Attempts["A3"];selected.Accept(true);
        await UntilAsync(()=>c.ReadVerifiedNativeTabStatus(a3.Id)?.State==NativeTabState.Connected &&
            selected.Viewport?.IsVisible==true,ct);
        var a3Session=new RdpSessionOperation.Session(44,"fixture-owner-a3",333,2,"rdp-tcp#fixture","Active");
        var proof=NativeTabLogoffCommand.Prepare(selected.FixturePeer!.Value,new(5,6,7,44),1,1,
            s=>s=="A3"?a3Session.OwnerSid:null,id=>id==44?a3Session:null)??throw new InvalidOperationException("Unable to form synthetic exact proof");
        bool verifiedWire = false;
        selected.Viewport!.ReadNativeLogoff = () => verifiedWire ? proof : null;
        c.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        c.AssertUnavailableNativeLogoffForFixture();
        verifiedWire = true;
        bool ownsWindows=true,consent=false,changeTab=false,staleAfterConsent=false;
        int confirmations=0,applied=0;string? target=null;
        c.InstallScopedNativeLogoffForFixture(
            owner=>ownsWindows && ReferenceEquals(owner,proof),
            owner=>
            {
                confirmations++;
                if(changeTab)c.FocusQaNativeTabForFixture("A2");
                if(staleAfterConsent)ownsWindows=false;
                return consent;
            },
            (owner,approved)=>
            {
                if(approved()){applied++;target=owner.Peer.Approval.Target.AccountId;return Task.FromResult(true);}
                return Task.FromResult(false);
            });
        c.RaiseScopedNativeLogoffForFixture();
        if(confirmations!=1 || applied!=0 || keep.Disposals!=0 || selected.Disposals!=0)
            throw new InvalidOperationException("Canceled native logoff had an effect.");
        consent=true;changeTab=true;
        c.RaiseScopedNativeLogoffForFixture();
        if(confirmations!=2 || applied!=0)throw new InvalidOperationException("Switched tab during dialog targeted the wrong account.");
        changeTab=false;staleAfterConsent=true;
        c.FocusQaNativeTabForFixture("A3");c.RaiseScopedNativeLogoffForFixture();
        if(confirmations!=3 || applied!=0)throw new InvalidOperationException("Old WTS login after confirmation was accepted.");
        staleAfterConsent=false;ownsWindows=true;
        c.RaiseScopedNativeLogoffForFixture();
        await UntilAsync(()=>selected.Disposals==1,ct);
        if(confirmations!=4 || applied!=1 || target!=a3.Id || keep.Disposals!=0 || port.BindCount!=2)
            throw new InvalidOperationException("Approved exact A3 logoff was not isolated.");
        c.FocusQaNativeTabForFixture("A2");c.CloseQaNativeTabForFixture();
        await UntilAsync(()=>keep.Disposals==1,ct);
        if(applied!=1 || confirmations!=4)throw new InvalidOperationException("Disconnect was treated as logoff.");
        a3.RdpUserName = originalLogin;
        Console.WriteLine("PASS real ConsolePage exact native Logoff with a normalized login and frozen viewport: unverified, cancel, switch, recycled session and scoped confirmation.");
    }

    private static Image? NativeFixtureImage(NativeRdpFrameViewport? viewport) =>
        viewport?.Content is NativeRdpAspectFrame { Child: Image image } ? image : null;

    private sealed class RenderOnlyFixtureProvider : IVerifiedNativeTabPresentation
    {
        internal readonly ConcurrentDictionary<string,MockAttempt> Attempts = new(StringComparer.Ordinal);
        private int _bindCount;
        internal int BindCount=>Volatile.Read(ref _bindCount);
        internal volatile bool RetryA3;
        internal readonly bool RealCanvas,MockPainted;
        internal RenderOnlyFixtureProvider(bool realCanvas=false,bool mockPainted=true)
        {
            if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
            (RealCanvas,MockPainted)=(realCanvas,mockPainted);
        }

        public NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact) => exact.AccountId switch
        {
            "fixture-a2" or "fixture-a3" => new(exact,new("c8172b5a-3c30-4818-aa0b-10266d28a172"),
                new("09b3a3bd-5ec5-4ab6-95b7-fd62357f1a2a"),new("3a6972d3-fe84-497f-a6ed-10866aa1c435"),
                new string('a',64),false,new(1920,1080)),
            _ => null
        };

        public IVerifiedNativeTabProvider Bind(SoulLinkNativeTarget exact,ContentControl mount)
        {
            Interlocked.Increment(ref _bindCount);
            return Attempts.GetOrAdd(exact.Profile,_=>new MockAttempt(this,exact,mount));
        }

        internal sealed class MockAttempt(RenderOnlyFixtureProvider owner,SoulLinkNativeTarget exact,ContentControl mount)
            : IVerifiedNativeTabProvider
        {
            private readonly TaskCompletionSource<bool> _gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _disposals;
            internal int Disposals=>Volatile.Read(ref _disposals);
            private readonly TaskCompletionSource<NativeTabDisconnect> _disconnect=new(TaskCreationOptions.RunContinuationsAsynchronously);
            private TaskCompletionSource<bool>? _finishDispose;
            internal void EndBeforeDisposal()
            {
                _finishDispose=new(TaskCreationOptions.RunContinuationsAsynchronously);
                _disconnect.TrySetResult(NativeTabDisconnect.Ended);
            }
            internal void FinishDisposal()=>_finishDispose?.TrySetResult(true);
            internal NativeRdpFrameViewport? Viewport {get;private set;}
            internal FrozenFixtureNative? FreezeNative {get;private set;}
            internal NativePeerProof? FixturePeer {get;private set;}
            internal MockManual Manual {get;}=new();
            internal sealed class MockManual : INativeSelectedManualView
            {
                private bool _visible,_pending,_accepted;
                internal int Clicks;
                internal void SetVisible(bool visible)
                { _visible=visible; if(!visible){_pending=false;_accepted=false;} }
                internal void Accept(){if(_visible && _pending)_accepted=true;}
                public NativeManualCondition InspectManualInput()=> !_visible?NativeManualCondition.Unavailable:
                    _accepted?NativeManualCondition.Taken:_pending?NativeManualCondition.Unlocking:NativeManualCondition.Locked;
                public void ClickTakeover(){Clicks++;if(_visible){_pending=!_pending;_accepted=false;}}
            }
            private NativeTabPresentation? _controls;
            private ContentControl OwnedMount => mount;
            private void MockVisibility(object sender,DependencyPropertyChangedEventArgs e)=>
                _controls?.SetViewportVisible(mount.IsVisible);
            internal void Accept(bool success)=>_gate.TrySetResult(success);
            public NativeTabApproval? ReadApproval(SoulLinkNativeTarget target)=>target==exact ? owner.ReadApproval(target) : null;

            public async Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval approval,CancellationToken ct)
            {
                bool ok = exact.Profile=="A3" && owner.RetryA3 || await _gate.Task.WaitAsync(ct);
                if(!ok) return new(NativePeerOutcome.Rejected);
                return new(NativePeerOutcome.Verified,new Stream(this,new(approval,Guid.NewGuid(),approval.PeerSha256)));
            }

            public Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(
                IVerifiedNativeRdpStream stream,NativePeerProof proof,Func<bool> current,CancellationToken ct) =>
                Task.FromResult<INativeRdpCredentialTicket?>(stream.Proof==proof && current() ? new Ticket(proof) : null);

            private async Task<INativeRdpConnection> AttachAsync(NativePeerProof proof,CancellationToken ct)
            {
                if(owner.RealCanvas)
                    return await mount.Dispatcher.InvokeAsync(()=>
                    {
                        var raster=proof.Approval.Requested;
                        var native=new FrozenFixtureNative(new(exact.Profile=="A2"?EnduranceSlot.A2:EnduranceSlot.A3,proof.TransportId),
                            raster.Width,raster.Height);
                        FreezeNative=native;
                        using var first=native.InitialFrame();
                        var actual=new NativeDeferredFrameConnection(mount,proof,raster,native,first);
                        Viewport=mount.Content as NativeRdpFrameViewport;
                        return actual;
                    },System.Windows.Threading.DispatcherPriority.Normal,ct).Task;
                await mount.Dispatcher.InvokeAsync(() => {
                    var bitmap = owner.MockPainted ? BitmapSource.Create(16, 9, 96, 96, PixelFormats.Bgr24, null,
                        Enumerable.Repeat((byte)160, 16 * 9 * 3).ToArray(), 16 * 3) : null;
                    var viewport = new NativeRdpFrameViewport(new Image{Source=bitmap});
                    viewport.Apply(new NativeRdpFit(NativeRdpFit.Stretch,false),1920,1080);
                    Viewport=viewport;
                    FixturePeer=proof;
                    viewport.Tag=Manual;
                    mount.Content=viewport;
                    _controls=new NativeTabPresentation(mount,plan=>
                    { viewport.Opacity=plan.Draw || plan.Freeze && owner.MockPainted?1:0;Manual.SetVisible(plan.Manual); },
                        ()=>owner.MockPainted?1:0,()=>owner.MockPainted?1:0,static()=>false);
                    mount.IsVisibleChanged+=MockVisibility;
                    _controls.SetViewportVisible(mount.IsVisible);
                },System.Windows.Threading.DispatcherPriority.Normal,ct).Task;
                return new Connection(this,proof);
            }

            private sealed class Stream(MockAttempt attempt,NativePeerProof proof):IVerifiedNativeRdpStream
            {
                public NativePeerProof Proof=>proof;
                public async Task<NativeSavedLogin> AuthenticateSavedAsync(INativeRdpCredentialTicket t,
                    Func<bool> current,CancellationToken ct)
                {
                    if(t.Binding!=proof || !current())return new(NativeLoginOutcome.SavedCredentialRejected);
                    var attached=await attempt.AttachAsync(proof,ct);
                    return new(NativeLoginOutcome.Authenticated,attached,proof.Approval.Requested);
                }
                public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
            }

            private sealed class Ticket(NativePeerProof proof):INativeRdpCredentialTicket
            {
                public NativePeerProof Binding=>proof;
                public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
            }

            private sealed class Connection(MockAttempt owner,NativePeerProof proof):INativeRdpConnection
            {
                public NativePeerProof Binding=>proof;
                public DevRdpRasterSize? NegotiatedSize=>proof.Approval.Requested;
                public Task<NativeTabDisconnect> Disconnected=>owner._disconnect.Task;
                public async ValueTask DisposeAsync()
                {
                    if(owner._finishDispose is {} delay)await delay.Task;
                    await owner.OwnedMount.Dispatcher.InvokeAsync(() => {
                        owner.OwnedMount.IsVisibleChanged-=owner.MockVisibility;
                        owner._controls?.Dispose();
                    }).Task;
                    Interlocked.Increment(ref owner._disposals);
                }
            }
        }
    }
}

public partial class ConsolePage
{
    internal void InstallScopedNativeLogoffForFixture(Func<NativeTabLogoffCommand.Owner,bool> windows,
        Func<NativeTabLogoffCommand.Owner,bool> confirm,Func<NativeTabLogoffCommand.Owner,Func<bool>,Task<bool>> apply)
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        _offlineLogoff=new(windows,confirm,apply);
    }

    internal void RaiseScopedNativeLogoffForFixture()
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        RefreshViewLogoffAffordance();
        if(!BtnLogoff.IsEnabled || !MoreViewLogoff.IsEnabled || BtnLogoff.Visibility!=Visibility.Visible)
            throw new InvalidOperationException("Exact current WTS fixture should enable original Logoff controls.");
        BtnLogoff.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,BtnLogoff));
    }

    internal void AssertUnavailableNativeLogoffForFixture()
    {
        if(!App.IsMainUiQaFixture || !HasNativeTab(_viewing) || BtnLogoff.Visibility!=Visibility.Visible ||
            MoreViewLogoff.Visibility!=Visibility.Visible || BtnLogoff.IsEnabled || MoreViewLogoff.IsEnabled ||
            !ToolTipService.GetShowOnDisabled(BtnLogoff) ||
            !string.Equals(BtnLogoff.ToolTip as string,NativeLogoffUnavailable,StringComparison.Ordinal))
            throw new InvalidOperationException("Existing native logoff affordance is absent or claims unsupported operation.");
        BtnLogoff.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,BtnLogoff));
        MoreViewLogoff.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,MoreViewLogoff));
    }

    internal bool? IsNativeHeaderGreenForFixture(string id)
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        var byId=_rows.Single(row=>row.Account.Id==id);
        var actual=(byId.ChipDot?.Foreground as SolidColorBrush)?.Color;
        var expected=(UiBrush.Get("MintBrush") as SolidColorBrush)?.Color;
        return actual!=null && expected!=null?actual==expected:null;
    }

    internal void AssertNativeHeaderForFixture(string id,bool connected,bool expectsNoInput=false)
    {
        if(IsNativeHeaderGreenForFixture(id)!=connected)
            throw new InvalidOperationException("Incorrect existing account header picture connection dot.");
        var tooltip=_rows.Single(row=>row.Account.Id==id).Chip?.ToolTip as string;
        if(tooltip==null || tooltip.Contains("\u753b\u9762\u8fde\u63a5\u5df2\u786e\u8ba4",StringComparison.Ordinal)!=connected ||
            expectsNoInput && !tooltip.Contains("\u952e\u9f20\u672a\u5c31\u7eea",StringComparison.Ordinal))
            throw new InvalidOperationException("Existing account header incorrectly conflates picture and manual input.");
    }

    internal void ClickExistingManualIndicatorForFixture()
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        if (!InputIndicator.IsVisible) throw new InvalidOperationException("The top input indicator cannot be used while hidden.");
        InputIndicator.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,0,MouseButton.Left)
        {RoutedEvent=UIElement.MouseLeftButtonUpEvent});
    }

    internal void AssertExistingManualIndicatorForFixture(NativeManualCondition expected)
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        RefreshInputIndicator();
        var (native,manual)=SelectedNativeManualView();
        var actual=manual?.InspectManualInput()??NativeManualCondition.Unavailable;
        string label = expected switch
        {
            NativeManualCondition.Taken => "键鼠已接管",
            NativeManualCondition.Locked => "键鼠未接管",
            NativeManualCondition.Unlocking => "正在接管",
            _ => "键鼠未就绪"
        };
        if(!native || !InputIndicator.IsVisible || actual!=expected || InputLabel.Text!=label)
            throw new InvalidOperationException($"Unexpected top input indicator. Expected {expected} / {label}; " +
                $"found {actual} / {InputLabel.Text}, native {native}, visible {InputIndicator.IsVisible}.");
    }

    internal bool NativeModeToolbarVisibleForFixture()=>App.IsMainUiQaFixture && BtnNativeViewMode.IsVisible;

    internal void VerifyNativeVideoSettingsForFixture()
    {
        if(!App.IsMainUiQaFixture || DepthCombo.IsVisible || !NativeDepthFormat.IsVisible ||
            !NativeDepthFormat.Text.Contains("CPU：远端 24 位 · 本地 32 位 BGRA",StringComparison.Ordinal) ||
            !NativeVideoOptionsHint.Text.Contains("按屏幕像素 1:1 查看",StringComparison.Ordinal) ||
            !Equals(RdpOriginalScaleOption.Content,"原大小（远程像素与屏幕像素 1:1）"))
            throw new InvalidOperationException("Native settings show old or unverified color/scaling capabilities.");
    }

    internal void VerifyNativeModeToolbarForFixture(DevGraphicsMode expected)
    {
        UpdateLayout();
        if (!App.IsMainUiQaFixture || !BtnNativeViewMode.IsVisible || !BtnDisconnect.IsVisible ||
            CurrentNativePresentationView()?.ReadPresentation() is not { } state || state.Requested != expected ||
            state.RemotePauseSupported || !PrepareNativePresentationMenu(BtnNativeViewMode))
            throw new InvalidOperationException($"Real native toolbar did not expose the mounted {expected} mode.");

        (MenuItem Item, DevGraphicsMode Mode, bool Enabled)[] options =
        [
            (NativeViewModeNormal, DevGraphicsMode.Normal, true),
            (NativeViewModeReduced, DevGraphicsMode.Reduced, true),
            (NativeViewModeHidden, DevGraphicsMode.Hidden, true),
            (NativeViewModeAuto, DevGraphicsMode.Auto, true),
            (NativeViewModeRemotePause, DevGraphicsMode.RemotePause, false)
        ];
        if (!NativeViewModeMenu.Items.OfType<MenuItem>().SequenceEqual(options.Select(option => option.Item)) ||
            options.Any(option => option.Item.IsEnabled != option.Enabled || option.Item.IsChecked != (option.Mode == expected)))
            throw new InvalidOperationException("The native menu did not expose its local modes and disable unsupported remote freeze.");
    }

    internal void ClickNativeModeForFixture(DevGraphicsMode mode)
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        var item=mode switch {
            DevGraphicsMode.Normal=>NativeViewModeNormal,
            DevGraphicsMode.Reduced=>NativeViewModeReduced,
            DevGraphicsMode.Hidden=>NativeViewModeHidden,
            _=>throw new InvalidOperationException()
        };
        BtnNativeViewMode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,BtnNativeViewMode));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,item));
    }

    internal void VerifyNativeConnectionSettingsForFixture()
    {
        if(!App.IsMainUiQaFixture || FindName("NativeTrustSettings")!=null ||
            FindName("BtnRevokeNativeTrust")!=null || !AutoDiscCheck.IsVisible ||
            !AccountAutoConnectCheck.IsVisible || !SafeDesktopCheck.IsVisible)
            throw new InvalidOperationException("Native account settings did not expose the normal connection options.");
    }

    private (ManualDevRdpPanel Outer, NativeTabLiveView Live, Grid Frame, ContentControl Mount) RenderOnlyPartsForFixture()
    {
        if(!App.IsMainUiQaFixture || _viewing==null || !_nativeTabs.TryGetValue(_viewing.Account.Id,out var tab) ||
            tab.Live==null)throw new InvalidOperationException("Verified tab was not reached through original Open.");
        var frame = tab.Live.Children.OfType<Grid>().Single();
        return (tab.Surface,tab.Live,frame,frame.Children.OfType<ContentControl>().Single());
    }

    internal string RenderOnlyStatusForFixture() =>
        RenderOnlyPartsForFixture().Live.Children.OfType<TextBlock>().Single().Text;

    internal void SetRenderOnlyConnectionInfoForFixture(bool show)
    {
        var (_, live, _, _) = RenderOnlyPartsForFixture();
        _viewing!.Account.RdpHideConnectionInfo = !show;
        live.RefreshConnectionInfo();
    }

    internal void VerifyRenderOnlyChromeForFixture(bool ready, string? transient = null, bool showConnectionInfo = true)
    {
        var (outer,live,frame,mount)=RenderOnlyPartsForFixture();
        UpdateLayout();
        if(!BtnDisconnect.IsVisible ||
            outer.Margin!=new Thickness(0) || !outer.IsVisible ||
            outer.Children.OfType<TextBlock>().Any(t=>t.IsVisible || t.ActualHeight>0) ||
            outer.Children.OfType<Button>().Any(t=>t.IsVisible) ||
            live.Children.OfType<Button>().Any())
            throw new InvalidOperationException("A native view still occupies space with duplicate chrome.");
        var status=live.Children.OfType<TextBlock>().Single();
        var connectionBar = live.Children.OfType<NativeConnectionBar>().Single();
        if(ready)
        {
            if (status.IsVisible || status.ActualHeight > 0 || connectionBar.IsVisible != showConnectionInfo ||
                !mount.IsVisible || mount.Content is not NativeRdpFrameViewport { IsVisible: true } viewport)
                throw new InvalidOperationException("The ready native tab did not show the configured chrome and viewport.");

            var dpi = VisualTreeHelper.GetDpi(outer);
            double tolerance = 1 / Math.Min(dpi.DpiScaleX, dpi.DpiScaleY) + 1e-6;
            double header = showConnectionInfo ? connectionBar.ActualHeight : 0;
            double inset = RdpInputProtectionAppearance.Read(App.Config.Settings).Thickness;
            var frameBounds = frame.TransformToVisual(outer).TransformBounds(new Rect(frame.RenderSize));
            var viewportBounds = viewport.TransformToVisual(outer).TransformBounds(new Rect(viewport.RenderSize));
            var pixels = viewport.VisibleContentBounds(outer);
            bool Matches(Rect actual, double left, double top, double right, double bottom) =>
                !actual.IsEmpty && actual.Width > 0 && actual.Height > 0 &&
                Math.Abs(actual.Left - left) <= tolerance && Math.Abs(actual.Top - top) <= tolerance &&
                Math.Abs(actual.Right - right) <= tolerance && Math.Abs(actual.Bottom - bottom) <= tolerance;

            if (showConnectionInfo && header <= 0 ||
                !Matches(frameBounds, 0, header, outer.ActualWidth, outer.ActualHeight) ||
                !Matches(viewportBounds, inset, header + inset, outer.ActualWidth - inset, outer.ActualHeight - inset) ||
                !Matches(pixels, viewportBounds.Left, viewportBounds.Top, viewportBounds.Right, viewportBounds.Bottom))
                throw new InvalidOperationException($"The ready picture left unused space. Host {outer.RenderSize}; " +
                    $"header {header}; inset {inset}; frame {frameBounds}; viewport {viewportBounds}; visible picture {pixels}.");
        }
        else if(mount.IsVisible || connectionBar.IsVisible || !status.IsVisible || transient==null ||
            !status.Text.Contains(transient,StringComparison.Ordinal) ||
            !ReferenceEquals(status.Style,TryFindResource("Caption")))
            throw new InvalidOperationException("No compact native pending/failure feedback.");
    }
}
