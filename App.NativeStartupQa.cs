using System;
using System.Collections.Generic;
using System.Windows;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink;

public partial class App
{
    internal static bool IsNativeStartupQaFixture {get;private set;}
    private const string NativeStartupQaArg="--dev-rdp-native-main-loaded-offline-fixture";

    private bool TryStartNativeStartupQa(StartupEventArgs e)
    {
        if(e.Args is not [NativeStartupQaArg])return false;
        // Use the normal WPF event and exact Console XAML, but never run unrelated
        // production App startup (config loader, relay, scheduler, updates, logs).
        IsMainUiQa=IsMainUiQaFixture=IsNativeStartupQaFixture=true;
        ShutdownMode=ShutdownMode.OnExplicitShutdown;
        base.OnStartup(e);
        _=Dispatcher.InvokeAsync(async ()=>
        {
            int result=0;
            try{await SoulLink.Views.MainWindow.VerifyNativeWindowStartupFixtureAsync(this);}
            catch(Exception ex){Console.Error.WriteLine(ex);result=70;}
            finally{Shutdown(result);}
        });
        return true;
    }

    internal void ResetNativeWindowStartupFixtureConfig(int spacingSeconds)
    {
        if(!IsNativeStartupQaFixture)throw new InvalidOperationException("Fixture guard");
        Config=new AppConfig();
        Config.Settings.StartupRdpSpacingSeconds = spacingSeconds;
        ConfigureLoginStartup(uiOnly: false);
        Config.Accounts.Add(new Account{Id="startup-a2",UserName="A2",RdpUserName="A2",
            RdpHost="127.0.0.2",RdpPort=3389,RdpBackend=RdpClientBackend.SoulLink,RdpWidth=1920,RdpHeight=1080});
        Config.Accounts.Add(new Account{Id="startup-a3",UserName="A3",RdpUserName="A3",
            RdpHost="127.0.0.4",RdpPort=3389,RdpBackend=RdpClientBackend.SoulLink,RdpWidth=1920,RdpHeight=1080});
        Config.Settings.AutoConnectAccountIds=new List<string>{"startup-a2"};
    }
}
