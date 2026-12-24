using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SoulLink.Models;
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
        if (fixture.FourAccounts) _offlineStartupConsole.EnableConfiguredTargetsForStartupFixture();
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
        VerifyStartupIntentRows();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct=timeout.Token;

        async Task Scenario(OfflineStartupProvider fixture,Func<ConsolePage,OfflineStartupProvider,Task> verify)
        {
            app.ResetNativeWindowStartupFixtureConfig(fixture.SpacingSeconds);
            if (fixture.FourAccounts)
            {
                App.Config.Accounts.Clear();
                App.Config.Accounts.AddRange(OfflineStartupProvider.OrdinaryTargets.Select((target,index)=>new Account
                {
                    Id=target.AccountId, UserName=target.Profile, RdpUserName=target.Login, RdpHost=target.Host,
                    RdpPort=target.Port, RdpBackend=RdpClientBackend.SoulLink, RdpWidth=1920, RdpHeight=1080,
                    DisplayName=$"测试显示名 {index+1}"
                }));
                App.Config.Settings.AutoConnectAccountIds=OfflineStartupProvider.OrdinaryTargets
                    .SkipLast(1).Select(target=>target.AccountId).ToList();
            }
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

        await Scenario(new(){FourAccounts=true},async (page,native)=>
        {
            RealWindow().Show();
            var authorized=App.Config.Settings.AutoConnectAccountIds.Where(id=>id!=OfflineStartupProvider.MissingGrant).ToArray();
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await UntilAsync(()=>authorized.All(id=>
                    page.ReadVerifiedNativeTabStatus(id)?.State==NativeTabState.Connected &&
                    page.NativeStartupForQa(id)==NativeStartupDecision.Submitted),budget.Token);
            }
            catch(OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                int connected=authorized.Count(id=>page.ReadVerifiedNativeTabStatus(id)?.State==NativeTabState.Connected);
                string decisions=string.Join(", ",authorized.Select(id=>$"{id}={page.NativeStartupForQa(id)}/{page.ReadVerifiedNativeTabStatus(id)?.State}"));
                throw new InvalidOperationException($"Background startup only connected {connected} of {authorized.Length} authorized accounts. Dials={native.Dials} {decisions}");
            }
            await UntilAsync(()=>page.NativeStartupForQa(OfflineStartupProvider.MissingGrant)==
                NativeStartupDecision.NoReadySavedApproval,ct);
            page.QueueNativeStartupFromMainWindow();
            await Task.Delay(20,ct);
            string uncheckedId=OfflineStartupProvider.OrdinaryTargets[^1].AccountId;
            if(native.Dials!=4 || native.StartupDials!=4 ||
                page.ReadVerifiedNativeTabStatus(uncheckedId)!=null ||
                page.ReadVerifiedNativeTabStatus(OfflineStartupProvider.MissingGrant)!=null ||
                page.NativeStartupHasSwitchedPageForQa())
                throw new InvalidOperationException("Four-account startup dialed an unauthorized, unchecked or duplicate target, or switched away from Overview.");
            Console.WriteLine("PASS startup connects four ordinary accounts in the background, including the accounts after a missing grant, with no unchecked or duplicate dial.");
        });

        var manualOnlyIds = new System.Collections.Generic.List<string>();
        await Scenario(new() { FourAccounts = true }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds = manualOnlyIds;
            var target = App.Config.Accounts.Single(account => account.Id == OfflineStartupProvider.MissingGrant);
            RealWindow().Show();
            page.Visibility = Visibility.Visible;
            page.SelectQaAccount(target);
            page.ClickQaOpenForFixture();
            await UntilAsync(() => page.ReadVerifiedNativeTabStatus(target.Id)?.State == NativeTabState.Connected, ct);
            if (native.Dials != 1 || native.StartupDials != 0 || App.Config.Settings.AutoConnectAccountIds.Count != 0)
                throw new InvalidOperationException("Manual open without a saved grant changed startup preferences.");
            manualOnlyIds = App.Config.Settings.AutoConnectAccountIds.ToList();
        });
        await Scenario(new() { FourAccounts = true }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds = manualOnlyIds;
            RealWindow().Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (native.Dials != 0 || OfflineStartupProvider.OrdinaryTargets.Any(t => page.NativeStartupForQa(t.AccountId) != null))
                throw new InvalidOperationException("Startup attempted to connect an unchecked account.");
            Console.WriteLine("PASS manual open without saved approval keeps all accounts unchecked on the next window startup.");
        });

        await Scenario(new() { FourAccounts = true }, async (page, native) =>
        {
            var checkedIds = OfflineStartupProvider.OrdinaryTargets
                .Where(target => target.AccountId != OfflineStartupProvider.MissingGrant)
                .Take(3).Select(target => target.AccountId).ToList();
            App.Config.Settings.AutoConnectAccountIds = checkedIds;
            var unselected = App.Config.Accounts.Single(account => account.Id == "startup-fourth");
            RealWindow().Show();
            await UntilAsync(() => checkedIds.All(id => page.ReadVerifiedNativeTabStatus(id)?.State ==
                NativeTabState.Connected), ct);
            if (native.StartupDials != 3 || page.ReadVerifiedNativeTabStatus(unselected.Id) != null)
                throw new InvalidOperationException("An unchecked account dialed with a restored startup authorization.");
            page.Visibility = Visibility.Visible;
            page.SelectQaAccount(unselected);
            page.ClickQaOpenForFixture();
            await UntilAsync(() => page.ReadVerifiedNativeTabStatus(unselected.Id)?.State == NativeTabState.Connected, ct);
            if (native.StartupDials != 3 || native.Dials != 4 || checkedIds.Contains(unselected.Id))
                throw new InvalidOperationException("Explicit Open failed without a startup checkbox, or altered the saved preference.");
            Console.WriteLine("PASS exactly three checked accounts start; an unchecked account with a prior grant can still be opened manually.");
        });

        await Scenario(new(){GrantOnRestore=1,RealCanvas=true},async (page,native)=>
        {
            var account=App.Config.Accounts[0];
            account.RdpInitialRenderMode=Models.RdpRenderMode.Auto;
            account.RdpInputIdleSeconds=1;
            RealWindow().Show();
            await UntilAsync(()=>page.ReadVerifiedNativeTabStatus(account.Id)?.State==NativeTabState.Connected,ct);
            var stream=native.Cpu ?? throw new InvalidOperationException("Missing background CPU session.");
            stream.PublishNewSurface(2,42);
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(6));
            try { await UntilAsync(()=>RdpViewStatus.Get(account.Id).State=="local-frozen",budget.Token); }
            catch(OperationCanceledException)
            {
                throw new InvalidOperationException($"Background Auto never froze on overview: {RdpViewStatus.Get(account.Id).State}");
            }
            if(page.IsVisible || page.NativeStartupHasSwitchedPageForQa() || native.Dials!=1 ||
                stream.PublishedFrames!=1 || stream.HiddenPolls==0)
                throw new InvalidOperationException("Background Auto switched pages, redialed or copied extra frames.");
            Console.WriteLine("PASS background CPU Auto freezes the first real bitmap without opening Remote Control or copying another frame.");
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

        await Scenario(new() { GrantOnRestore = 1, GrantA3 = true, SpacingSeconds = 5 }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds.Add("startup-a3");
            if (App.LoginSequence != null || App.Config.Settings.CheckUpdatesBeforeAutoConnect)
                throw new InvalidOperationException("Spacing fixture unexpectedly enabled startup updates.");
            long start = Environment.TickCount64;
            RealWindow().Show();
            await UntilAsync(() => page.NativeStartupForQa("startup-a2") == NativeStartupDecision.Submitted, ct);
            if (native.A3Restores != 1 || page.NativeStartupForQa("startup-a3") != null)
                throw new InvalidOperationException("Second account did not wait in the startup queue.");
            await UntilAsync(() => page.NativeStartupForQa("startup-a3") == NativeStartupDecision.Submitted, ct);
            if (Environment.TickCount64 - start < 4950 || page.NativeStartupHasSwitchedPageForQa())
                throw new InvalidOperationException("Unmarked startup ignored configured RDP spacing.");
            await UntilAsync(() => native.StartupDials == 2, ct);
            Console.WriteLine("PASS unmarked startup without updates spaces two automatic submissions by five seconds.");
        });

        await Scenario(new() { GrantOnRestore = 1, GrantA3 = true, SpacingSeconds = 1 }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds.Add("startup-a3");
            RealWindow().Show();
            await UntilAsync(() => native.A3Restores == 1, ct);
            App.Config.Settings.AutoConnectAccountIds.Remove("startup-a3");
            await UntilAsync(() => page.NativeStartupForQa("startup-a3") == NativeStartupDecision.ScopeChanged, ct);
            if (native.Dials != 1) throw new InvalidOperationException("Queued startup dialed a revoked account.");
            Console.WriteLine("PASS revoking a queued account during startup spacing prevents its dial.");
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
            App.Config.Settings.RdpLayoutMode = (int)ConsoleLayoutMode.Single;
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
            if (page.IsVisible || page.NativeStartupHasSwitchedPageForQa() || native.StartupDials != 2 || native.Dials != 2)
                throw new InvalidOperationException("Late GPU provider must start both tabs without navigation.");
            Console.WriteLine("PASS late provider starts both pinned tabs in single view and leaves Overview active.");
        });

        await Scenario(new() { GrantOnRestore = 1, GrantA3 = true }, async (page, native) =>
        {
            App.Config.Settings.AutoConnectAccountIds.Add("startup-a3");
            App.Config.Settings.RdpLayoutMode = (int)ConsoleLayoutMode.Single;
            App.Config.Accounts[0].RdpNativeGraphicsAdapter = App.Config.Accounts[1].RdpNativeGraphicsAdapter = "auto";
            RealWindow().Show();
            await UntilAsync(() => page.ReadVerifiedNativeTabStatus("startup-a2")?.State == NativeTabState.Connected &&
                page.ReadVerifiedNativeTabStatus("startup-a3")?.State == NativeTabState.Connected, ct);
            if (page.IsVisible || page.NativeStartupHasSwitchedPageForQa() || native.StartupDials != 2 || native.Dials != 2)
                throw new InvalidOperationException("Automatic connections waited for a click or took over the current page.");
            Console.WriteLine("PASS both automatic adapters connect once without clicking A3 or leaving Overview.");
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
            true, TimeSpan.Zero, 0, null, 1, NativeTabFreezeState.Retained);
        var unavailable = local with { AutoPauseTargetUnavailable = true };
        var waiting = local with { AutoRemotePauseRequested = true };
        var sent = waiting with { RemoteOutput = DevNativeOutputState.SuppressWritten };
        if (local.DisplayLabel != "自动 · 本地已冻结" || unavailable.DisplayLabel != local.DisplayLabel ||
            (local with { Requested = DevGraphicsMode.Hidden }).DisplayLabel != "本地已冻结" ||
            waiting.DisplayLabel != "自动 · 等待停传核验" || sent.DisplayLabel != "自动 · 已发送停传请求" ||
            (sent with { Effective = DevActualGraphicsMode.RemotePaused }).DisplayLabel != "自动 · RDP 已暂停" ||
            local.WaitingForRemoteFreeze || new RdpViewStatus.Snapshot(local.OverviewState).Label != "本地画面已冻结" ||
            unavailable.OverviewState != local.OverviewState || !waiting.WaitingForRemoteFreeze ||
            new RdpViewStatus.Snapshot(waiting.OverviewState).Label != "等待停传核验" ||
            new RdpViewStatus.Snapshot((waiting with { RemoteOutput = DevNativeOutputState.WriteFailed }).OverviewState).Label != "停传请求失败" ||
            new RdpViewStatus.Snapshot(sent.OverviewState).Label != "已发送停传请求" ||
            new RdpViewStatus.Snapshot((sent with { Effective = DevActualGraphicsMode.RemotePaused }).OverviewState).Label != "RDP 已暂停" ||
            (sent with { Effective = DevActualGraphicsMode.AwaitingRemoteResume }).OverviewState != "restoring")
            throw new InvalidOperationException("Overview confused a frozen local picture with pending or confirmed remote suppression.");
        Console.WriteLine("PASS local session checks accept an exact non-test account and reject other owners and console sessions; freeze status distinguishes remote suppression.");

        var (present, noElevation) = (SoulLinkRdpModule.HostBlock.None, SoulLinkRdpModule.HostBlock.Elevation);
        if (SoulLinkRdpModule.EvaluateHost(true, true, true, false, false, false, () => true) != present ||
            SoulLinkRdpModule.EvaluateHost(true, true, true, false, false, false, () => false) != noElevation ||
            SoulLinkRdpModule.EvaluateHost(true, true, false, false, false, false, () => true) != SoulLinkRdpModule.HostBlock.Executable ||
            SoulLinkRdpModule.EvaluateHost(true, true, true, false, true, false, () => true) != SoulLinkRdpModule.HostBlock.DataOverride)
            throw new InvalidOperationException("RDP host prerequisites mislabeled an elevated process.");
        Console.WriteLine("PASS RDP host prerequisites diagnose executable name, data overrides and actual elevation separately.");
    }

    private static void VerifyStartupIntentRows()
    {
        var list = new StackPanel();
        var summary = new TextBlock();
        int authorizations = 0;
        var rows = new StartupRdpRows(list, summary, (id, selected) =>
        {
            if (id != "temporarily-unverified" || !selected)
                throw new InvalidOperationException("Explicit authorization targeted another account.");
            authorizations++;
        }, _ => throw new InvalidOperationException("Unexpected navigation from authorization button."));
        rows.Bind([
            new("account-first", "甲", StartupRdpAvailability.SoulLinkAuthorized, true, true),
            new("account-second", "乙", StartupRdpAvailability.SoulLinkAuthorized, true, true),
            new("temporarily-unverified", "丙", StartupRdpAvailability.SoulLinkPending, true, true),
            new("account-fourth", "丁", StartupRdpAvailability.SoulLinkPending, false, true),
        ]);
        var boxes = list.Children.OfType<StackPanel>().SelectMany(row => row.Children.OfType<CheckBox>()).ToArray();
        var action = ((StackPanel)list.Children[2]).Children.OfType<Button>().Single();
        if (!boxes.Select(box => box.IsChecked == true).SequenceEqual(new[] { true, true, true, false }) ||
            !summary.Text.Contains("2 个符合", StringComparison.Ordinal) || authorizations != 0 ||
            action.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Startup UI concealed a saved selection or used it to grant consent.");
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (authorizations != 1 || boxes[2].IsChecked != true)
            throw new InvalidOperationException("Explicit authorization changed the startup preference.");
        Console.WriteLine("PASS startup Settings shows saved selections independently from runtime authorization.");
    }

    private sealed class OfflineStartupProvider : IVerifiedNativeTabPresentation,INativeStartupQaAuthority
    {
        internal const string MissingGrant="startup-missing-grant";
        internal static readonly SoulLinkNativeTarget[] OrdinaryTargets=
        [
            new("startup-first","deskuser27","deskuser27","127.0.0.5",3389,true),
            new("startup-second","studio29","studio29","127.0.0.6",3389,true),
            new(MissingGrant,"operator30","operator30","127.0.0.10",3389,true),
            new("startup-third","localplayer31","localplayer31","127.0.0.7",3389,true),
            new("startup-fourth","gameoperator35","gameoperator35","127.0.0.8",3389,true),
            new("startup-unchecked","operator37","operator37","127.0.0.9",3389,true)
        ];
        private readonly Guid _enrollment=Guid.NewGuid(),_owner=Guid.NewGuid(),_revision=Guid.NewGuid();
        internal int GrantOnRestore;
        internal int SpacingSeconds;
        internal bool HoldRoundTwo;
        internal bool GrantA3;
        internal bool FourAccounts;
        internal bool RealCanvas;
        internal FrozenFixtureNative? Cpu;
        public bool Available { get; set; } = true;
        internal readonly TaskCompletionSource<bool> Resume=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _rounds;
        internal int Restores,A3Restores,Dials,StartupDials;
        internal string? LastRole;
        private int _saved;
        private bool Valid(SoulLinkNativeTarget t)=>FourAccounts ? OrdinaryTargets.Contains(t) :
            t.LocalDelivery && (t.AccountId=="startup-a2" && t.Profile=="A2" && t.Host=="127.0.0.2" ||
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
            (FourAccounts && t.AccountId != MissingGrant || t.AccountId == "startup-a2" && Volatile.Read(ref _saved) != 0 ||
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
                    new Stream(new(approval,Guid.NewGuid(),approval.PeerSha256),content,owner)));
            }
            public Task<INativeRdpCredentialTicket?> LeaseSavedAfterVerificationAsync(IVerifiedNativeRdpStream stream,
                NativePeerProof proof,Func<bool> current,CancellationToken ct)=>
                Task.FromResult<INativeRdpCredentialTicket?>(stream.Proof==proof && current()?new Ticket(proof):null);
        }
        private sealed class Ticket(NativePeerProof peer):INativeRdpCredentialTicket
        {public NativePeerProof Binding=>peer;public ValueTask DisposeAsync()=>ValueTask.CompletedTask;}
        private sealed class Stream(NativePeerProof peer,ContentControl content,OfflineStartupProvider owner):IVerifiedNativeRdpStream
        {
            public NativePeerProof Proof=>peer;
            public async Task<NativeSavedLogin> AuthenticateSavedAsync(INativeRdpCredentialTicket t,Func<bool> current,CancellationToken ct)
            {
                if(t.Binding!=peer || !current())return default;
                if (owner.RealCanvas)
                {
                    var raster=peer.Approval.Requested;
                    var connection=await content.Dispatcher.InvokeAsync(()=>
                    {
                        var cpu=owner.Cpu=new FrozenFixtureNative(new(EnduranceSlot.A2,peer.TransportId),raster.Width,raster.Height);
                        using var first=cpu.InitialFrame();
                        return new NativeDeferredFrameConnection(content,peer,raster,cpu,first);
                    },DispatcherPriority.Background,ct).Task;
                    return new(NativeLoginOutcome.Authenticated,connection,raster);
                }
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

public partial class ConsolePage
{
    internal void EnableConfiguredTargetsForStartupFixture()
    {
        if (!App.IsNativeStartupQaFixture || FixtureStartupAuthority == null)
            throw new InvalidOperationException("Fixture guard");
        _supportsConfiguredRdpTargets = true;
    }
}
