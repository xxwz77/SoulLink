using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private ConsolePage? _qaConsole;
    private ComboBox? _qaAccounts;
    private QaFixtureProvider? _qaFixture;

    // Real main-window type and ConsolePage. Compose only its account/Connect surface:
    // the production shell eagerly constructs unrelated pages with load/save work.
    internal MainWindow(IReadOnlyList<Account> accounts,bool fixture)
    {
        Title="SoulLink DEV · RDP 主窗口验收（不运行自动任务）";
        Width=1050;Height=690;MinWidth=720;MinHeight=490;
        WindowStartupLocation=fixture?WindowStartupLocation.Manual:WindowStartupLocation.CenterScreen;
        if(fixture){Top=-20000;Left=-20000;ShowActivated=false;ShowInTaskbar=false;}
        var root=new DockPanel{Margin=new Thickness(20)};
        root.SetResourceReference(Panel.BackgroundProperty,"DesktopSurface");
        var header=new StackPanel{Margin=new Thickness(0,0,0,14)};
        header.Children.Add(new TextBlock{Text="RDP 主窗口验收",FontSize=22,FontWeight=FontWeights.SemiBold});
        header.Children.Add(new TextBlock{Text="仅验收已登记账号的手动 RDP。正常配置、自动连接与其它会话不会由此窗口修改。",
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,8)});
        _qaAccounts=new ComboBox{ItemsSource=accounts,DisplayMemberPath=nameof(Account.UserName),MinWidth=200,HorizontalAlignment=HorizontalAlignment.Left};
        System.Windows.Automation.AutomationProperties.SetName(_qaAccounts,"选择 DEV 验收账号");
        header.Children.Add(_qaAccounts);
        DockPanel.SetDock(header,Dock.Top);root.Children.Add(header);
        _qaFixture=fixture?new QaFixtureProvider():null;
        _qaConsole=new ConsolePage(_qaFixture,true);
        root.Children.Add(_qaConsole);
        Content=root;
        _qaAccounts.SelectionChanged+=(_,_)=>{if(_qaAccounts.SelectedItem is Account account)_qaConsole.SelectQaAccount(account);};
        _qaAccounts.SelectedIndex=0;
        if(!fixture)
        {
            bool closing=false,allowed=false;
            Closing+=async (_,e)=>{
                if(allowed)return;
                e.Cancel=true;
                if(closing)return;
                closing=true;
                try{await _qaConsole.CloseQaViewAsync();}
                finally{allowed=true;_=Dispatcher.BeginInvoke(new Action(Close));}
            };
        }
    }

    internal async Task VerifyQaEntryForFixtureAsync()
    {
        if(!ConfigStore.VerifyBackendFormatForQaFixture())
            throw new InvalidOperationException("Backend JSON roundtrip or legacy defaults changed.");
        if(_qaConsole==null || _qaAccounts?.Items.Count!=2 || _qaFixture==null ||
           !App.IsMainUiQaFixture || !ReferenceEquals(Application.Current.MainWindow,this))
            throw new InvalidOperationException("Not the real main-window QA branch.");
        await VerifyQaOpenSelectionAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _qaConsole.VerifyNormalQaSelectorForFixture(false);
        _qaConsole.ClickQaOpenForFixture();
        while(_qaFixture.Targets.Count<1)await Task.Delay(10,timeout.Token);
        await _qaConsole.VerifyNativeBackgroundRefusesForFixtureAsync();
        await Dispatcher.InvokeAsync(UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        await VerifyVisibilityOnRealTabAsync(_qaFixture.Connections[0],timeout.Token);
        _qaConsole.ShowQaConfigForFixture();
        _qaConsole.VerifyNormalQaSelectorForFixture(true);
        if(_qaFixture.Targets.Count!=1) throw new InvalidOperationException("Other backend silently reused SoulLink.");
        _qaAccounts.SelectedIndex=1;
        _qaConsole.VerifyNormalQaSelectorForFixture(false);
        _qaConsole.ClickQaOpenForFixture();
        while(_qaFixture.Targets.Count<2)await Task.Delay(10,timeout.Token);
        if(!_qaFixture.Targets.SequenceEqual(new[]{"A2","A3"}) || !_qaConsole.IsQaNativeTabForFixture("A3"))
            throw new InvalidOperationException("Wrong owner/target in normal tabs.");
        var a3=_qaFixture.Connections[1];
        a3.Start();
        await UntilAsync(()=>a3.Session!=null,timeout.Token);
        var portrait=a3.Session!;
        await UntilAsync(()=>portrait.WantsPaint,timeout.Token);
        await portrait.Frame(1);
        await UntilAsync(()=>a3.Card!.ReadOfflineFixture().FramesPainted==1,timeout.Token);
        _qaConsole.SetNativeViewportForOfflineFixture(NativeRdpFit.Complete,true);
        await UntilAsync(()=>a3.Card!.ViewportForOfflineFixture() is { Stretch: Stretch.Uniform } viewport &&
            Math.Abs(viewport.RasterAspect-(double)portrait.PixelWidth/portrait.PixelHeight)<1e-9 &&
            _qaConsole.LockedViewportRatio==0,timeout.Token);
        if(a3.Starts!=1 || a3.Disposals!=0)throw new InvalidOperationException("The other native tab did not use its own portrait raster.");
        _qaConsole.SetNativeViewportForOfflineFixture(NativeRdpFit.Stretch,false);
        Console.WriteLine("PASS second native tab uses its own portrait raster instead of another account's ratio");
        _qaConsole.ShowQaConfigForFixture();
        // Reopen A2 while A3 is alive; switching must leave A3's exact handle running.
        _qaAccounts.SelectedIndex=0;
        _qaConsole.ClickQaOpenForFixture();
        await UntilAsync(()=>_qaFixture.Connections.Count==3,timeout.Token);
        var secondA2=_qaFixture.Connections[2];
        secondA2.Start();
        await UntilAsync(()=>secondA2.Session!=null,timeout.Token);
        _qaConsole.FocusQaNativeTabForFixture("A3");
        if(!_qaConsole.IsQaNativeTabForFixture("A3") || secondA2.Disposals!=0 || a3.Starts!=1)
            throw new InvalidOperationException("Independent tab took over a sibling.");
        _qaConsole.CloseQaNativeTabForFixture();
        await UntilAsync(()=>a3.Disposals==1,timeout.Token);
        if(secondA2.Disposals!=0 || _qaFixture.Connections.Count!=3)
            throw new InvalidOperationException("Closing A3 touched A2 or retried.");
        await _qaConsole.CloseQaViewAsync();
        await VerifyQaRenderOnlyForFixtureAsync();
        await VerifyQaNativeScopedLogoffForFixtureAsync();
        await VerifyFrozenNativeCanvasForFixtureAsync();
        Console.WriteLine("PASS real App QA startup: three-way selector and saved-backend defaults, exact mock A2 and A3 opens, native auto/login/reconnect safely refused.");
    }

    private async Task VerifyQaOpenSelectionAsync()
    {
        var console = _qaConsole!;
        var provider = _qaFixture!;
        var a2 = App.Config.Accounts.Single(account => account.Id == "fixture-a2");
        var a3 = App.Config.Accounts.Single(account => account.Id == "fixture-a3");
        var a2Backend = a2.RdpBackend;
        var a3Backend = a3.RdpBackend;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await Dispatcher.InvokeAsync(UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        try
        {
            console.VerifyQaOpenSelectionScrollForFixture();
            a2.RdpBackend = a3.RdpBackend = RdpClientBackend.SoulLink;
            console.CheckQaOpenFromListForFixture(a2.Id);
            console.ClickQaOpenSelectedForFixture(1);
            await UntilAsync(() => provider.Connections.Count == 1, timeout.Token);
            var first = provider.Connections[0];
            first.Start();
            await UntilAsync(() => first.Session != null, timeout.Token);
            var originalSession = first.Session;
            if (!console.IsQaNativeTabForFixture("A2"))
                throw new InvalidOperationException("A single checked SoulLink RDP user did not open its own tab.");

            console.ShowQaConfigForFixture();
            console.CheckQaOpenFromListForFixture(a3.Id);
            console.ClickQaOpenSelectedForFixture(2);
            await UntilAsync(() => provider.Connections.Count == 2, timeout.Token);
            if (!provider.Targets.SequenceEqual(new[] { "A2", "A3" }) || !console.IsQaNativeTabForFixture("A3") ||
                first.Starts != 1 || first.Disposals != 0 || !ReferenceEquals(first.Session, originalSession))
                throw new InvalidOperationException("Opening both checked users opened an extra connection or replaced the existing one.");
            Console.WriteLine("PASS checked SoulLink RDP opens one and two selected users, preserves an existing connection, and keeps the user list scroll and editor in place.");
        }
        finally
        {
            console.SetRdpOpenSelected(a2.Id, false);
            console.SetRdpOpenSelected(a3.Id, false);
            await console.CloseQaViewAsync();
            a2.RdpBackend = a2Backend;
            a3.RdpBackend = a3Backend;
            provider.Targets.Clear();
            provider.Connections.Clear();
            console.SelectQaAccount(a2);
        }
    }

    private async Task VerifyVisibilityOnRealTabAsync(QaFixtureProvider.Connection a2,CancellationToken ct)
    {
        if(!_qaConsole!.IsQaNativeTabForFixture("A2"))throw new InvalidOperationException("A2 opened outside its real tab.");
        a2.Start();
        await UntilAsync(()=>a2.Session!=null,ct);
        var same=a2.Session!;
        await UntilAsync(()=>same.WantsPaint,ct);
        await same.Frame(1);
        await UntilAsync(()=>a2.Card!.ReadOfflineFixture().FramesPainted==1,ct);
        OnDeactivated(EventArgs.Empty); // actual WPF focus-loss notification, without stealing focus
        await Task.Delay(70,ct);
        if(a2.Disposals!=0 || !same.ScopeStillValid())throw new InvalidOperationException("Focus loss revoked the open tab.");
        WindowState=WindowState.Minimized;
        Hide(); // Win+D equivalent: WPF minimization and ancestor visibility transition.
        while(same.WantsPaint){await same.Pulse();await Task.Delay(30,ct);}
        long accepted= same.Reads;
        await same.Frame(2);
        await UntilAsync(()=>same.Reads>accepted,ct);
        if(a2.Disposals!=0 || a2.Starts!=1 || !same.ScopeStillValid() || a2.Card!.ReadOfflineFixture().FramesPainted!=1)
            throw new InvalidOperationException("Minimize destroyed the link or counted a hidden paint.");
        WindowState=WindowState.Normal;
        Show();
        while(!same.WantsPaint){await same.Pulse();await Task.Delay(30,ct);}
        if(!ReferenceEquals(a2.Session,same) || a2.Card!.ReadOfflineFixture().FramesPainted!=1 ||
            !a2.Card.HasSurfaceForOfflineFixture())
            throw new InvalidOperationException("Restore lost the last surface or reused it as a fresh frame.");
        await same.Frame(3);
        await UntilAsync(()=>a2.Card.ReadOfflineFixture().FramesPainted==2,ct);
        if(a2.Starts!=1 || a2.Disposals!=0 || !ReferenceEquals(a2.Session,same))
            throw new InvalidOperationException("Fresh restore used a different logical transport.");
        _qaConsole.FocusQaNativeTabForFixture("A2");
        if(_qaFixture!.Connections.Count!=1)throw new InvalidOperationException("Focusing its tab reopened it.");
        await VerifyDisplayModesOnTabAsync(a2,same,ct);
        await VerifyNativeSizingOnTabAsync(a2,same,ct);
        Console.WriteLine("PASS real A2 tab: deactivated/Win+D hide-show kept the same transport and surface; only fresh frame advanced paint, no rebound");
    }

    private async Task VerifyNativeSizingOnTabAsync(QaFixtureProvider.Connection a2,
        QaFixtureProvider.Session same,CancellationToken ct)
    {
        var card=a2.Card!;
        var console=_qaConsole!;
        long before=card.ReadOfflineFixture().FramesPainted;
        console.SetNativeViewportForOfflineFixture(NativeRdpFit.Stretch,false);
        await UntilAsync(()=>card.ViewportForOfflineFixture() is
            {Stretch:Stretch.Fill,Scroll:ScrollBarVisibility.Disabled},ct);

        console.SetNativeViewportForOfflineFixture(NativeRdpFit.Original,false);
        var dpi=VisualTreeHelper.GetDpi(card);
        var expected=NativeRdpFrameViewport.ExactDevicePixels(same.PixelWidth,same.PixelHeight,dpi);
        await UntilAsync(()=>card.ViewportForOfflineFixture() is {Scroll:ScrollBarVisibility.Auto} p && p.PixelSize==expected,ct);
        var logical=NativeRdpFrameViewport.ExactDevicePixels(1600,900,new DpiScale(1.25,1.5));
        if(logical!=new Size(1280,600))throw new InvalidOperationException("Original scale not converted from physical pixels.");

        console.SetNativeViewportForOfflineFixture(NativeRdpFit.Complete,false);
        await UntilAsync(()=>card.ViewportForOfflineFixture() is
            {Stretch:Stretch.Uniform,Scroll:ScrollBarVisibility.Disabled},ct);
        Width=MinWidth;Height=MinHeight; // small real viewport
        UpdateLayout();
        await Task.Delay(95,ct);
        Width=1260;Height=540; // wide real viewport
        UpdateLayout();
        console.SetNativeViewportForOfflineFixture(NativeRdpFit.Complete,true);
        await UntilAsync(()=>card.ViewportForOfflineFixture() is { Stretch: Stretch.Uniform } viewport &&
            Math.Abs(viewport.RasterAspect-(double)same.PixelWidth/same.PixelHeight)<1e-9 &&
            console.LockedViewportRatio==0,ct);
        if(a2.Starts!=1 || a2.Disposals!=0 || !ReferenceEquals(a2.Session,same) ||
            card.ReadOfflineFixture().FramesPainted!=before || !card.ShowsSurfaceForOfflineFixture())
            throw new InvalidOperationException("Local scale, aspect lock or window size changed the transport or counted a new frame.");
        console.SetNativeViewportForOfflineFixture(NativeRdpFit.Stretch,false);
        Console.WriteLine("PASS local scale (fill/1:1/fit), small and wide normal tab, native raster aspect and physical DPI conversion; no extra paint or reopen");
    }

    private static async Task VerifyDisplayModesOnTabAsync(QaFixtureProvider.Connection a2,
        QaFixtureProvider.Session same,CancellationToken ct)
    {
        var card=a2.Card!;
        long before=card.ReadOfflineFixture().FramesPainted;
        a2.ChangeMode(DevGraphicsMode.Reduced);
        await UntilAsync(()=>card.ReadOfflineFixture().Graphics.Actual==DevActualGraphicsMode.Reduced,ct);
        if(!card.ShowsSurfaceForOfflineFixture() || card.ReadOfflineFixture().FramesPainted!=before)
            throw new InvalidOperationException("Reduced on static desktop discarded or recounted the validated view.");

        a2.ChangeMode(DevGraphicsMode.Hidden);
        while(same.WantsPaint){await same.Pulse();await Task.Delay(30,ct);}
        if(card.ShowsSurfaceForOfflineFixture() || !card.HasSurfaceForOfflineFixture())
            throw new InvalidOperationException("Local no-draw failed to hide yet retain the surface.");
        await same.Pulse(); // accepted wire data, not evidence of a decoded or displayed frame
        await Task.Delay(75,ct);
        if(card.ReadOfflineFixture().FramesPainted!=before || a2.Disposals!=0)
            throw new InvalidOperationException("Traffic-only local hide affected paint or connection.");
        a2.ChangeMode(DevGraphicsMode.Normal);
        await UntilAsync(card.ShowsSurfaceForOfflineFixture,ct);
        if(card.ReadOfflineFixture().FramesPainted!=before)
            throw new InvalidOperationException("Static cached restoration was counted as new paint.");
        while(!same.WantsPaint){await same.Pulse();await Task.Delay(30,ct);}
        await same.Frame(4);
        await UntilAsync(()=>card.ReadOfflineFixture().FramesPainted==before+1,ct);

        a2.ChangeMode(DevGraphicsMode.RemotePause); // fixture peer advertises no suppression
        await UntilAsync(()=>card.ReadOfflineFixture().Graphics.Degraded && !card.ShowsSurfaceForOfflineFixture(),ct);
        a2.ChangeMode(DevGraphicsMode.Normal);
        await UntilAsync(card.ShowsSurfaceForOfflineFixture,ct);
        if(a2.Starts!=1 || a2.Disposals!=0 || card.ReadOfflineFixture().FramesPainted!=before+1)
            throw new InvalidOperationException("Unsupported remote pause was conflated with a graphics reactivation.");
        await same.Output(DevNativeOutputState.ResumeWritten);
        await UntilAsync(()=>!card.HasSurfaceForOfflineFixture() &&
            card.ReadOfflineFixture().Graphics.Actual==DevActualGraphicsMode.AwaitingRemoteResume,ct);
        await same.Output(DevNativeOutputState.FreshRasterAfterResume);
        await UntilAsync(()=>card.ReadOfflineFixture().Graphics.Actual==DevActualGraphicsMode.Normal,ct);
        if(card.HasSurfaceForOfflineFixture() || card.ReadOfflineFixture().FramesPainted!=before+1)
            throw new InvalidOperationException("Remote resume exposed a pre-suppression image.");
        while(!same.WantsPaint){await same.Pulse();await Task.Delay(30,ct);}
        await same.Frame(5);
        await UntilAsync(()=>card.ReadOfflineFixture().FramesPainted==before+2,ct);
        if(a2.Starts!=1 || a2.Disposals!=0)throw new InvalidOperationException("True resume restarted the mock transport.");
        Console.WriteLine("PASS Normal/Reduced/No-draw/Normal on a real tab: static same-session surface restored, traffic-only pulses do not count; true remote resume waited for the fresh raster.");
    }

    private static async Task UntilAsync(Func<bool> condition,CancellationToken ct)
    {while(!condition())await Task.Delay(12,ct);}

    private sealed class QaFixtureProvider:IManualDevRdpProvider
    {
        internal readonly List<string> Targets=new();
        internal readonly List<Connection> Connections=new();
        public bool IsAvailableFor(SoulLinkNativeTarget t)=>App.IsMainUiQaFixture && (t.Profile,t.AccountId) is
            ("A2","fixture-a2") or ("A3","fixture-a3");
        public Task<IAsyncDisposable?> OpenVerifiedAsync(SoulLinkNativeTarget t,ContentControl host,Func<bool> current,CancellationToken token)
        {
            if(!IsAvailableFor(t)||!current())throw new InvalidOperationException("Unsafe fixture scope");
            Targets.Add(t.Profile);
            var test=new Connection(current);
            var slot=t.Profile=="A2"?EnduranceSlot.A2:EnduranceSlot.A3;
            var card=new DevRdpEnduranceWindow.InlineAcceptanceCard(slot,test,current);
            test.Card=card;Connections.Add(test);
            host.Content=card;
            return Task.FromResult<IAsyncDisposable?>(card);
        }

        internal sealed class Connection(Func<bool> scope):IDevEnduranceRuntime,IDevEnduranceReviewDetails
        {
            internal DevRdpEnduranceWindow.InlineAcceptanceCard? Card;
            internal Session? Session;
            internal int Starts,Disposals;
            private bool _reviewed;
            public Task<DevReviewOutcome> ReviewDetailsWithoutConnectingAsync()
            {_reviewed=scope();return Task.FromResult(_reviewed?DevReviewOutcome.Passed:DevReviewOutcome.Superseded);}
            public Task<bool> ReviewWithoutConnectingAsync()=>Task.FromResult(false);
            public void RevokeReview()=>_reviewed=false;
            public bool CanStart(EnduranceSlot _) => _reviewed && scope();
            public Task<IDevEnduranceSession?> StartAuthorizedAsync(EnduranceAttempt attempt,CancellationToken ct)
            {
                if(!CanStart(attempt.Slot))return Task.FromResult<IDevEnduranceSession?>(null);
                _reviewed=false;Interlocked.Increment(ref Starts);
                Session=new Session(attempt,scope,()=>Interlocked.Increment(ref Disposals));
                return Task.FromResult<IDevEnduranceSession?>(Session);
            }
            internal void ChangeMode(DevGraphicsMode mode)
            {
                var pane=(DockPanel)((GroupBox)Card!.Content).Content;
                pane.Children.OfType<StackPanel>().Single().Children.OfType<ComboBox>().Single().SelectedIndex=(int)mode;
            }

            internal void Start()
            {
                var pane=(DockPanel)((GroupBox)Card!.Content).Content;
                var buttons=pane.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
                buttons[^1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent,buttons[^1]));
                if(!buttons[0].IsEnabled)throw new InvalidOperationException("Mock review did not arm the separate Connect.");
                buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent,buttons[0]));
            }
        }

        internal sealed class Session(EnduranceAttempt attempt,Func<bool> scope,Action dispose):IDevEnduranceSession
        {
            private readonly Channel<EndurancePoll> _events=Channel.CreateUnbounded<EndurancePoll>();
            internal volatile bool WantsPaint;
            internal long Reads;
            internal int PixelWidth=>attempt.Slot==EnduranceSlot.A2?1600:384;
            internal int PixelHeight=>attempt.Slot==EnduranceSlot.A2?900:576;
            public EnduranceAttempt Attempt=>attempt;
            internal bool ScopeStillValid()=>scope();
            internal ValueTask Frame(long revision)=>_events.Writer.WriteAsync(new(attempt,EndurancePollKind.NewFrame,
                new EnduranceFrame(attempt,revision,PixelWidth,PixelHeight,new byte[checked(PixelWidth*PixelHeight*4)]),true,1));
            internal ValueTask Pulse()=>_events.Writer.WriteAsync(new(attempt,EndurancePollKind.TransportPulse,NamedLogin:true,AcceptedPdus:1));
            internal ValueTask Output(DevNativeOutputState state)=>_events.Writer.WriteAsync(new(attempt,
                EndurancePollKind.TransportPulse,NamedLogin:true,AcceptedPdus:1,
                Output:new DevNativeOutputStatus(DevNativeOutputCapability.Suppress|DevNativeOutputCapability.RefreshRect,state,2,4)));
            public ValueTask<EndurancePoll> ReadNextAsync(CancellationToken ct)=>_events.Reader.ReadAsync(ct);
            public ValueTask<EndurancePoll> ReadNextAsync(EndurancePresentation presentation,CancellationToken ct)
            {
                WantsPaint=presentation.Visible;Interlocked.Increment(ref Reads);
                return ReadNextAsync(ct);
            }
            public ValueTask DisposeAsync(){dispose();_events.Writer.TryComplete();return ValueTask.CompletedTask;}
        }
    }
}
