using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private readonly ConsolePage? _offlineStartupConsole;

    private MainWindow(OfflineStartupProvider fixture)
    {
        if(!App.IsNativeStartupQaFixture)throw new InvalidOperationException("Fixture guard");
        Width=1040;Height=660;Top=-20000;Left=-20000;
        ShowInTaskbar=false;ShowActivated=false;WindowStartupLocation=WindowStartupLocation.Manual;
        var page=new Grid();
        page.Children.Add(new TextBlock{Text="Overview (offline startup fixture)"});
        _offlineStartupConsole=new ConsolePage(null,true,fixture){Visibility=Visibility.Collapsed,MainWindowRef=this};
        page.Children.Add(_offlineStartupConsole);
        Content=page;
        // This is the actual normal-production handler, not a direct policy call.
        Loaded+=MainWindow_Loaded;
        Closed+=(_,_)=>_offlineStartupConsole.OnMainWindowClosed();
    }

    internal static async Task VerifyNativeWindowStartupFixtureAsync(App app)
    {
        if(!App.IsNativeStartupQaFixture)throw new InvalidOperationException("Fixture guard");
        VerifyLocalSessionAndFreezeStatus();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct=timeout.Token;

        async Task Scenario(OfflineStartupProvider fixture,Func<ConsolePage,OfflineStartupProvider,Task> verify)
        {
            app.ResetNativeWindowStartupFixtureConfig();
            var window=new MainWindow(fixture);
            app.MainWindow=window;
            try
            {
                await verify(window._offlineStartupConsole!,fixture);
                if(!window.IsVisible)throw new InvalidOperationException("Test did not show real WPF window");
            }
            finally
            {
                await window._offlineStartupConsole!.CloseQaViewAsync();
                window.Close();
            }
        }
        MainWindow RealWindow()=>app.MainWindow as MainWindow??throw new InvalidOperationException("Missing fixture window");

        await Scenario(new(){GrantOnRestore=3,HoldRoundTwo=true},async (page,native)=>
        {
            if(native.Dials!=0 || native.Restores!=0)throw new InvalidOperationException("Attempt before normal Loaded");
            var win=RealWindow();win.Show();
            await UntilAsync(()=>page.NativeStartupForQa("startup-a2")==NativeStartupDecision.WaitingForSavedApproval,ct);
            if(native.Dials!=0 || page.NativeStartupHasSwitchedPageForQa() || page.IsVisible)
                throw new InvalidOperationException("Preparation dialed or switched page");
            native.Resume.SetResult(true);
            await UntilAsync(()=>page.ReadVerifiedNativeTabStatus("startup-a2")?.State==NativeTabState.Connected,ct);
            if(native.Dials!=1 || native.StartupDials!=1 || native.LastRole!="A2" || native.A3Restores!=0 ||
                page.NativeStartupForQa("startup-a2")!=NativeStartupDecision.Submitted || page.NativeStartupHasSwitchedPageForQa())
                throw new InvalidOperationException("Late restored A2 did not open exactly one background tab");
            if (RdpViewStatus.Get("startup-a2").State is not ("connected" or "normal"))
                throw new InvalidOperationException("Overview did not show the authenticated background connection before opening RDP.");
            page.QueueNativeStartupFromMainWindow(); // repeated Loaded/activation must not redial
            await Task.Delay(20,ct);
            if(native.Dials!=1)throw new InvalidOperationException("Repeated window hook dialed twice");
            Console.WriteLine("PASS normal MainWindow.Loaded on collapsed account page: delayed existing grant resumes exactly 1 background A2; unchecked A3 and foreground unchanged.");
        });

        await Scenario(new(){GrantOnRestore=int.MaxValue},async (page,native)=>
        {
            RealWindow().Show();
            await UntilAsync(()=>page.NativeStartupForQa("startup-a2")==NativeStartupDecision.NoReadySavedApproval,ct);
            if(native.Dials!=0 || native.Restores!=6)throw new InvalidOperationException("Missing grant retried beyond startup budget or dialed");
            // Same read-only method called by SettingsPage.RefreshStartupRdpRows.
            native.GrantOnRestore=native.Restores+1;
            await page.RestoreNativeStartupTrustAsync(App.Config.Accounts[0]);
            if(!page.HasSavedNativeStartupTrust(App.Config.Accounts[0]) || native.Dials!=0)
                throw new InvalidOperationException("Settings did not stay read-only after boot expired");
            Console.WriteLine("PASS bounded boot absent authorization never dials; later original Settings restore displays grant without starting a session.");
        });

        await Scenario(new(){GrantOnRestore=2,HoldRoundTwo=true},async (page,native)=>
        {
            RealWindow().Show();
            await UntilAsync(()=>page.NativeStartupForQa("startup-a2")==NativeStartupDecision.WaitingForSavedApproval,ct);
            App.Config.Settings.AutoConnectAccountIds.Clear(); // synthetic only
            native.Resume.SetResult(true);
            await UntilAsync(()=>page.NativeStartupForQa("startup-a2")==NativeStartupDecision.ScopeChanged,ct);
            if(native.Dials!=0 || native.Restores!=1)throw new InvalidOperationException("Revoked opt-in was resurrected");
            Console.WriteLine("PASS unchecking exact A2 while boot preflight waits sends no connection or fallback.");
        });

        await Scenario(new(){GrantOnRestore=2,HoldRoundTwo=true},async (page,native)=>
        {
            RealWindow().Show();
            await UntilAsync(()=>page.NativeStartupForQa("startup-a2")==NativeStartupDecision.WaitingForSavedApproval,ct);
            page.Visibility=Visibility.Visible;
            page.SelectQaAccount(App.Config.Accounts[0]);page.ClickQaOpenForFixture();
            await UntilAsync(()=>page.ReadVerifiedNativeTabStatus("startup-a2")?.State==NativeTabState.Connected,ct);
            native.Resume.SetResult(true);
            await UntilAsync(()=>page.NativeStartupForQa("startup-a2")==NativeStartupDecision.ExistingPreview,ct);
            if(native.Dials!=1 || native.StartupDials!=0 || native.LastRole!="A2")
                throw new InvalidOperationException("Manual Open raced a duplicate startup dial");
            Console.WriteLine("PASS real Open Picture during delayed startup uses one manual stream; boot attaches no duplicate.");
        });

        await Scenario(new() { GrantOnRestore = 1, GrantA3 = true }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds.Add("startup-a3");
            App.Config.Accounts[1].RdpNativeGraphicsAdapter = "8086-offline-fixture";
            var window = RealWindow();
            window.WindowState = WindowState.Minimized;
            window.Show();
            await UntilAsync(() => page.NativeStartupForQa("startup-a3") == NativeStartupDecision.PicturePageBusy, ct);
            await UntilAsync(() => page.ReadVerifiedNativeTabStatus("startup-a2")?.State == NativeTabState.Connected, ct);
            await Task.Delay(150, ct);
            if (native.Dials != 1 || native.A3Restores != 1 || !ReferenceEquals(window, RealWindow()))
                throw new InvalidOperationException("Waiting for the GPU viewport must leave the CPU connection active without rechecking the A3 grant.");
            page.Visibility = Visibility.Visible;
            window.WindowState = WindowState.Normal;
            await UntilAsync(() => page.ReadVerifiedNativeTabStatus("startup-a3")?.State == NativeTabState.Connected, ct);
            if (native.Dials != 2 || native.StartupDials != 2 || native.LastRole != "A3" ||
                page.NativeStartupForQa("startup-a3") != NativeStartupDecision.Submitted ||
                App.Config.Accounts[1].RdpNativeGraphicsAdapter != "8086-offline-fixture")
                throw new InvalidOperationException("Viewport readiness must submit both original automatic connections exactly once.");
            Console.WriteLine("PASS minimized boot starts CPU A2, then a restored view automatically starts GPU A3 with its saved adapter.");
        });

        await Scenario(new() { GrantOnRestore = 1, GrantA3 = true }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds.Add("startup-a3");
            App.Config.Accounts[1].RdpNativeGraphicsAdapter = "8086-offline-fixture";
            var window = RealWindow();
            window.WindowState = WindowState.Minimized;
            window.Show();
            await UntilAsync(() => page.NativeStartupForQa("startup-a3") == NativeStartupDecision.PicturePageBusy, ct);
            App.Config.Settings.AutoConnectAccountIds.Remove("startup-a3");
            page.Visibility = Visibility.Visible;
            window.WindowState = WindowState.Normal;
            await UntilAsync(() => page.NativeStartupForQa("startup-a3") == NativeStartupDecision.ScopeChanged, ct);
            if (native.Dials != 1) throw new InvalidOperationException("Viewport readiness restored a revoked opt-in.");
            Console.WriteLine("PASS disabling A3 while waiting prevents its deferred connection.");
        });

        await Scenario(new() { GrantOnRestore = 1, GrantA3 = true, Available = false }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds.Add("startup-a3");
            App.Config.Settings.RdpLayoutMode = 1;
            App.Config.Accounts[0].RdpNativeGraphicsAdapter = "10DE-offline-fixture";
            App.Config.Accounts[1].RdpNativeGraphicsAdapter = "8086-offline-fixture";
            RealWindow().Show();
            await page.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, ct);
            if (native.Dials != 0 || page.IsVisible)
                throw new InvalidOperationException("Startup used a provider before it was available.");
            native.Available = true;
            page.ResumeNativeStartupWithAvailablePresentation();
            await UntilAsync(() => page.ReadVerifiedNativeTabStatus("startup-a2")?.State == NativeTabState.Connected &&
                page.ReadVerifiedNativeTabStatus("startup-a3")?.State == NativeTabState.Connected, ct);
            if (!page.IsVisible || native.StartupDials != 2 || native.Dials != 2)
                throw new InvalidOperationException("Late GPU provider startup did not reveal and start both tabs.");
            Console.WriteLine("PASS late provider opens the console from the default Overview and submits both GPU startup tabs.");
        });
    }

    private static void VerifyLocalSessionAndFreezeStatus()
    {
        const int sessionId = 44;
        var login = new SoulLinkNativeTarget("fixture-account", "fixture-local-user", "fixture-local-user", "127.0.0.4", 3389, true);
        var fingerprint = new string('a', 64);
        var approval = new NativeTabApproval(login, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), fingerprint, false, new(1920, 1080));
        var peer = new NativePeerProof(approval, Guid.NewGuid(), fingerprint);
        var wire = new SameStreamSessionHint(5, 6, 7, sessionId);
        var rdpSession = new RdpSessionOperation.Session(sessionId, "fixture-owner", 333, 2, "rdp-tcp#fixture", "Active");
        string ResolveUser(string name) => name == login.Profile ? rdpSession.OwnerSid : "fixture-other-owner";
        RdpSessionOperation.Session? Inspect(int id) => id == sessionId ? rdpSession : null;
        if (NativeTabLogoffCommand.Prepare(peer, wire, 1, 1, ResolveUser, Inspect) == null ||
            NativeTabLogoffCommand.Prepare(peer, wire, 1, sessionId, ResolveUser, Inspect) != null ||
            NativeTabLogoffCommand.Prepare(peer, wire, 1, 1, ResolveUser, _ => rdpSession with { OwnerSid = "fixture-other-owner" }) != null)
            throw new InvalidOperationException("Exact local login still depends on a fixture profile name or accepts the wrong owner.");

        var local = new NativeTabPresentationStatus(DevGraphicsMode.Auto, DevActualGraphicsMode.Hidden,
            true, TimeSpan.Zero, 0, null, 1, NativeTabFreezeState.Retained, AutoRemotePauseRequested: true);
        var sent = local with { RemoteOutput = DevNativeOutputState.SuppressWritten };
        if (!local.WaitingForRemoteFreeze || new RdpViewStatus.Snapshot(local.OverviewState).Label != "本地画面已冻结" ||
            new RdpViewStatus.Snapshot(sent.OverviewState).Label != "已发送停传请求" ||
            new RdpViewStatus.Snapshot((sent with { Effective = DevActualGraphicsMode.RemotePaused }).OverviewState).Label != "RDP 已停传")
            throw new InvalidOperationException("Overview confused a frozen local picture with pending or confirmed remote suppression.");
        Console.WriteLine("PASS local session checks accept an exact non-test account and reject other owners and console sessions; freeze status distinguishes remote suppression.");
    }

    private sealed class OfflineStartupProvider : IVerifiedNativeTabPresentation,INativeStartupQaAuthority
    {
        private readonly Guid _enrollment=Guid.NewGuid(),_owner=Guid.NewGuid(),_revision=Guid.NewGuid();
        internal int GrantOnRestore;
        internal bool HoldRoundTwo;
        internal bool GrantA3;
        public bool Available { get; set; } = true;
        internal readonly TaskCompletionSource<bool> Resume=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _rounds;
        internal int Restores,A3Restores,Dials,StartupDials;
        internal string? LastRole;
        private int _saved;
        private static bool Valid(SoulLinkNativeTarget t)=>t.LocalDelivery &&
            (t.AccountId=="startup-a2" && t.Profile=="A2" && t.Host=="127.0.0.2" ||
             t.AccountId=="startup-a3" && t.Profile=="A3" && t.Host=="127.0.0.4");
        private NativeTabApproval? Plan(SoulLinkNativeTarget t,bool auto)=>Valid(t)?
            new(t,_enrollment,_owner,_revision,new string('a',64),auto,new(1920,1080)):null;
        public Task RestoreExisting(SoulLinkNativeTarget t)
        {
            if(t.AccountId=="startup-a3")A3Restores++;
            if(t.AccountId=="startup-a2" && ++Restores>=GrantOnRestore)Volatile.Write(ref _saved,1);
            return Task.CompletedTask;
        }
        public NativeTabApproval? ReadExisting(SoulLinkNativeTarget t)=>
            (t.AccountId == "startup-a2" && Volatile.Read(ref _saved) != 0 ||
                t.AccountId == "startup-a3" && GrantA3 && A3Restores > 0) ? Plan(t, true) : null;
        public async Task Delay(TimeSpan interval)
        {
            if(++_rounds==2 && HoldRoundTwo)await Resume.Task;
            await Task.Delay(12);
        }
        public NativeTabApproval? ReadApproval(SoulLinkNativeTarget t)=>Plan(t,false);
        public IVerifiedNativeTabProvider Bind(SoulLinkNativeTarget target,ContentControl presentation)=>
            new Provider(this,target,presentation);
        private sealed class Provider(OfflineStartupProvider owner,SoulLinkNativeTarget target,ContentControl content)
            : IVerifiedNativeTabProvider
        {
            public NativeTabApproval? ReadApproval(SoulLinkNativeTarget exact)=>exact==target?owner.ReadApproval(exact):null;
            public NativeTabApproval? ReadBackgroundApproval(SoulLinkNativeTarget exact)=>exact==target?owner.ReadExisting(exact):null;
            public Task<NativePeerOpen> VerifyPeerAsync(NativeTabApproval approval,CancellationToken ct)
            {
                bool authorized=approval.PermitUnattended?ReadBackgroundApproval(target)==approval:ReadApproval(target)==approval;
                if(!authorized || ct.IsCancellationRequested)return Task.FromResult(new NativePeerOpen(NativePeerOutcome.Rejected));
                Interlocked.Increment(ref owner.Dials);
                if(approval.PermitUnattended)Interlocked.Increment(ref owner.StartupDials);
                owner.LastRole=target.Profile;
                return Task.FromResult(new NativePeerOpen(NativePeerOutcome.Verified,
                    new Stream(new(approval,Guid.NewGuid(),approval.PeerSha256),content)));
            }
            public Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(IVerifiedNativeRdpStream stream,
                NativePeerProof proof,Func<bool> current,CancellationToken ct)=>
                Task.FromResult<INativeRdpCredentialTicket?>(stream.Proof==proof && current()?new Ticket(proof):null);
        }
        private sealed class Ticket(NativePeerProof peer):INativeRdpCredentialTicket
        {public NativePeerProof Binding=>peer;public ValueTask DisposeAsync()=>ValueTask.CompletedTask;}
        private sealed class Stream(NativePeerProof peer,ContentControl content):IVerifiedNativeRdpStream
        {
            public NativePeerProof Proof=>peer;
            public async Task<NativeSavedLogin> AuthenticateSavedAsync(INativeRdpCredentialTicket t,Func<bool> current,CancellationToken ct)
            {
                if(t.Binding!=peer || !current())return default;
                await content.Dispatcher.InvokeAsync(()=>content.Content=new Border(),DispatcherPriority.Background,ct).Task;
                return new(NativeLoginOutcome.Authenticated,new Preview(peer),peer.Approval.Requested);
            }
            public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        }
        private sealed class Preview(NativePeerProof peer):INativeRdpConnection
        {
            public NativePeerProof Binding=>peer;
            public DevRdpRasterSize? NegotiatedSize=>peer.Approval.Requested;
            public Task<NativeTabDisconnect> Disconnected {get;}=new TaskCompletionSource<NativeTabDisconnect>().Task;
            public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
        }
    }
}
