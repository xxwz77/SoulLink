using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink;

public partial class App
{
    private const string MainUiQaArg="--dev-rdp-main-ui-qa";
    private const string MainUiQaFixtureArg="--dev-rdp-main-ui-qa-offline-fixture";
    internal static bool IsMainUiQa { get; private set; }
    internal static bool IsMainUiQaFixture { get; private set; }

    private bool TryStartMainUiQa(StartupEventArgs e)
    {
        if(!e.Args.Any(arg=>arg.StartsWith(MainUiQaArg,StringComparison.OrdinalIgnoreCase)))return false;
        IsMainUiQa=true; // Exit skips the normal global shutdown and settings restoration.
        IsMainUiQaFixture=e.Args is [MainUiQaFixtureArg];
        ShutdownMode=ShutdownMode.OnExplicitShutdown;
        if(e.Args is not [MainUiQaArg] and not [MainUiQaFixtureArg])
        {Shutdown(64);return true;}
        base.OnStartup(e);
        try
        {
            if(!IsMainUiQaFixture)
            {
                if(!BoundDevA3.IsInstalledAcceptanceHost ||
                    !string.Equals(AppIdentity.Name,"SoulLink",StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show("只可从已登记的 DEV 安装启动此验收。","SoulLink DEV 验收");
                    Shutdown(65);return true;
                }
                if(!Ipc.TryAcquire() || Ipc.Owned==null)
                {
                    MessageBox.Show("无法独占 DEV 窗口。没有操作已运行的程序或现有会话。","SoulLink DEV 验收");
                    Shutdown(66);return true;
                }
                _instanceMutex=Ipc.Owned;
            }

            // No production AppConfig.Load, default accounts, migration, secret reads,
            // profile override, writes, listeners, tray, scheduler or deployment.
            Config=new AppConfig();
            if(IsMainUiQaFixture)
            {
                AddQaTarget(new("fixture-a2","A2","A2","127.0.0.2",3389,true),new(1920,1080));
                AddQaTarget(new("fixture-a3","A3","A3","127.0.0.4",3389,true),new(1920,1080));
            }
            else
            {
                if(BoundDevA2.ReadBoundSelection() is {} a2)AddQaTarget(a2.Target,a2.Geometry);
                if(BoundDevA3.ReadBoundSelection() is {} a3)AddQaTarget(a3.Target,a3.Geometry);
            }
            if(Config.Accounts.Count==0 ||
                Config.Accounts.Select(a=>a.Id).Distinct(StringComparer.Ordinal).Count()!=Config.Accounts.Count)
            {
                MessageBox.Show("未找到唯一、已登记的 DEV 验收账号。尚未连接或记录凭据。","SoulLink DEV 验收");
                Shutdown(67);return true;
            }
            var window=new MainWindow(Config.Accounts,IsMainUiQaFixture);
            MainWindow=_window=window;
            if(IsMainUiQaFixture)
            {
                window.Loaded+=async (_,_)=>{int code=0;try{await window.VerifyQaEntryForFixtureAsync();}catch(Exception ex)
                    {Console.Error.WriteLine(ex.Message);code=68;}finally{Shutdown(code);}};
                window.Show(); // test fixture positions off-screen and never creates a real provider
            }
            else
            {
                window.Closed+=(_,_)=>Shutdown(0);
                window.Show();
            }
        }
        catch(Exception error)
        {
            if(IsMainUiQaFixture)Console.Error.WriteLine(error);
            if(!IsMainUiQaFixture)MessageBox.Show("主窗口验收模式未打开。没有启动自动任务。","SoulLink DEV 验收");
            Shutdown(69);
        }
        return true;
    }

    private static void AddQaTarget(SoulLinkNativeTarget target,DevRdpRasterSize? geometry)
    {
        var row=new Account{Id=target.AccountId,UserName=target.Profile,RdpUserName=target.Login,
            RdpHost=target.Host,RdpPort=target.Port};
        if(geometry is {} raster){row.RdpWidth=raster.Width;row.RdpHeight=raster.Height;}
        Config.Accounts.Add(row);
    }

    private void ReleaseQaMutex()
    {
        try{_instanceMutex?.ReleaseMutex();}catch(Exception){}
        _instanceMutex?.Dispose();
        _instanceMutex=null;
    }
}
